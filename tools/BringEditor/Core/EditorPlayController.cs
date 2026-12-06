using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BringEngine.Assets.Data;

namespace BringEditor.Core;

public enum EditorPlayState : byte
{
    Idle = 0,
    Building = 1,
    Running = 2,
}

public enum EditorPlaySource : byte
{
    BuildAndPlay = 0,
    PublishedExe = 1,
}

internal enum EditorPlayPlanKind : byte
{
    None = 0,
    BuildAndRunCsproj = 1,
    RunExecutable = 2,
}

internal readonly struct EditorPlayPlan
{
    public readonly EditorPlayPlanKind Kind;
    public readonly string TargetPath;
    public readonly string WorkingDirectory;
    public readonly string DisplayLabel;
    public readonly bool LaunchWindowed;
    public readonly string FallbackNote;
    public readonly string Error;

    public EditorPlayPlan(
        EditorPlayPlanKind kind,
        string targetPath,
        string workingDirectory,
        string displayLabel,
        bool launchWindowed,
        string fallbackNote,
        string error)
    {
        Kind = kind;
        TargetPath = targetPath;
        WorkingDirectory = workingDirectory;
        DisplayLabel = displayLabel;
        LaunchWindowed = launchWindowed;
        FallbackNote = fallbackNote;
        Error = error;
    }

    public ProcessStartInfo CreateBuildStartInfo()
    {
        var psi = CreateRedirectedStartInfo("dotnet", WorkingDirectory);
        psi.ArgumentList.Add("build");
        psi.ArgumentList.Add(TargetPath);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("Release");
        psi.ArgumentList.Add("--disable-build-servers");
        psi.ArgumentList.Add("-nr:false");
        psi.ArgumentList.Add("--nologo");
        return psi;
    }

    public ProcessStartInfo CreateRunStartInfo()
    {
        if (Kind == EditorPlayPlanKind.BuildAndRunCsproj)
        {
            var psi = CreateRedirectedStartInfo("dotnet", WorkingDirectory);
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("--no-build");
            psi.ArgumentList.Add("--project");
            psi.ArgumentList.Add(TargetPath);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("Release");
            if (LaunchWindowed)
            {
                psi.ArgumentList.Add("--");
                psi.ArgumentList.Add("--windowed");
            }

            return psi;
        }

        var exePsi = CreateRedirectedStartInfo(TargetPath, WorkingDirectory);
        if (LaunchWindowed)
        {
            exePsi.ArgumentList.Add("--windowed");
        }

        return exePsi;
    }

    internal static ProcessStartInfo CreateRedirectedStartInfo(string fileName, string workingDirectory)
    {
        return new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
    }
}

/// <summary>
/// Out-of-process Play / Stop / Async Build &amp; Play controller for Bring Editor.
/// Streams stdout/stderr into a bounded thread-safe queue drained once per UI frame into <see cref="EditorConsoleLog"/>.
/// Zero OOP inheritance, zero in-process assembly loading, and deterministic full-tree process cleanup on Stop/Dispose.
/// </summary>
public sealed class EditorPlayController
{
    public const int MaxQueuedLogLines = 2048;
    private const int OutputFlushTimeoutMs = 2000;
    private const int StopWaitTimeoutMs = 1500;

    private readonly struct QueuedPlayLog
    {
        public readonly EditorLogLevel Level;
        public readonly string Message;

        public QueuedPlayLog(EditorLogLevel level, string message)
        {
            Level = level;
            Message = message;
        }
    }

    private readonly object _stateLock = new();
    private readonly ConcurrentQueue<QueuedPlayLog> _logQueue = new();

    private EditorPlayState _state = EditorPlayState.Idle;
    private int _sessionId;
    private Process? _activeProcess;
    private string _activeLabel = string.Empty;
    private int? _lastExitCode;
    private bool _disposed;

    private int _queuedLogCount;
    private int _droppedLogCount;

    public EditorPlaySource Source { get; set; } = EditorPlaySource.BuildAndPlay;

    public bool LaunchWindowed { get; set; } = true;

    public bool AutoSaveOnPlay { get; set; } = true;

    public EditorPlayState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public bool IsActive => State != EditorPlayState.Idle;

    public string ActiveLabel
    {
        get
        {
            lock (_stateLock)
            {
                return _activeLabel;
            }
        }
    }

    public int? LastExitCode
    {
        get
        {
            lock (_stateLock)
            {
                return _lastExitCode;
            }
        }
    }

    /// <summary>
    /// Resolves whether Play should build and run a <c>.csproj</c> or directly launch a prebuilt executable.
    /// </summary>
    internal static EditorPlayPlan ResolvePlayPlan(
        string projectRoot,
        in BringProjectData projData,
        string? explicitGameExePath,
        bool explicitGameExe,
        EditorPlaySource source,
        bool launchWindowed)
    {
        string fullRoot = string.IsNullOrWhiteSpace(projectRoot)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(projectRoot);

        bool hasExplicitRejection = false;
        string explicitRejectionNote = string.Empty;

        if (explicitGameExe && string.IsNullOrWhiteSpace(explicitGameExePath))
        {
            hasExplicitRejection = true;
            explicitRejectionNote = "Configured --game-exe path is empty.";
        }
        else if (!string.IsNullOrWhiteSpace(explicitGameExePath))
        {
            if (BringProjectSystem.TryResolveProjectPath(fullRoot, explicitGameExePath.AsSpan(), out string resolvedExplicit))
            {
                if (!File.Exists(resolvedExplicit))
                {
                    if (explicitGameExe)
                    {
                        hasExplicitRejection = true;
                        explicitRejectionNote = $"Configured --game-exe not found: '{resolvedExplicit}'.";
                    }
                }
                else if (!BringProjectSystem.IsPlatformRunnableFile(resolvedExplicit))
                {
                    hasExplicitRejection = true;
                    explicitRejectionNote = $"Game executable is not runnable on this OS: '{resolvedExplicit}'.";
                }
            }
            else if (explicitGameExe)
            {
                hasExplicitRejection = true;
                explicitRejectionNote = $"Invalid --game-exe path: '{explicitGameExePath}'.";
            }
        }

        if (source == EditorPlaySource.BuildAndPlay)
        {
            if (BringProjectSystem.TryDetectGameCsproj(fullRoot, in projData, out string csproj))
            {
                string label = Path.GetFileNameWithoutExtension(csproj);
                return new EditorPlayPlan(
                    EditorPlayPlanKind.BuildAndRunCsproj,
                    csproj,
                    fullRoot,
                    label,
                    launchWindowed,
                    fallbackNote: string.Empty,
                    error: string.Empty);
            }

            if (TryResolveRunnableExecutable(fullRoot, in projData, explicitGameExePath, out string fallbackExe))
            {
                string exeDir = Path.GetDirectoryName(fallbackExe) ?? fullRoot;
                string label = Path.GetFileName(fallbackExe);
                return new EditorPlayPlan(
                    EditorPlayPlanKind.RunExecutable,
                    fallbackExe,
                    exeDir,
                    label,
                    launchWindowed,
                    fallbackNote: $"No game .csproj found; launching executable '{label}'.",
                    error: string.Empty);
            }

            string err = hasExplicitRejection
                ? $"{explicitRejectionNote} No game .csproj or runnable executable found under '{fullRoot}'."
                : $"No game .csproj or runnable executable found under '{fullRoot}'. Configure .bproj, pass --game-exe <path>, or build into dist/.";
            return new EditorPlayPlan(EditorPlayPlanKind.None, string.Empty, fullRoot, string.Empty, launchWindowed, string.Empty, err);
        }

        // PublishedExe mode
        if (explicitGameExe && hasExplicitRejection)
        {
            return new EditorPlayPlan(
                EditorPlayPlanKind.None,
                string.Empty,
                fullRoot,
                string.Empty,
                launchWindowed,
                fallbackNote: string.Empty,
                error: explicitRejectionNote);
        }

        if (TryResolveRunnableExecutable(fullRoot, in projData, explicitGameExePath, out string exePath))
        {
            string exeDir = Path.GetDirectoryName(exePath) ?? fullRoot;
            string label = Path.GetFileName(exePath);
            return new EditorPlayPlan(
                EditorPlayPlanKind.RunExecutable,
                exePath,
                exeDir,
                label,
                launchWindowed,
                fallbackNote: string.Empty,
                error: string.Empty);
        }

        if (BringProjectSystem.TryDetectGameCsproj(fullRoot, in projData, out string fallbackCsproj))
        {
            string label = Path.GetFileNameWithoutExtension(fallbackCsproj);
            string note = hasExplicitRejection
                ? $"{explicitRejectionNote} Falling back to Build & Play for '{label}'."
                : $"No runnable published executable found; falling back to Build & Play for '{label}'.";
            return new EditorPlayPlan(
                EditorPlayPlanKind.BuildAndRunCsproj,
                fallbackCsproj,
                fullRoot,
                label,
                launchWindowed,
                fallbackNote: note,
                error: string.Empty);
        }

        string pubErr = hasExplicitRejection
            ? $"{explicitRejectionNote} No runnable published executable or fallback .csproj found under '{fullRoot}'."
            : $"No runnable published executable or fallback .csproj found under '{fullRoot}'. Pass --game-exe <path>, configure .bproj, or build into dist/.";
        return new EditorPlayPlan(EditorPlayPlanKind.None, string.Empty, fullRoot, string.Empty, launchWindowed, string.Empty, pubErr);
    }

    /// <summary>
    /// Starts (or restarts) an out-of-process build/play session. Must be called from the main UI thread.
    /// </summary>
    public bool StartPlay(
        string projectRoot,
        in BringProjectData projData,
        string? explicitGameExePath,
        bool explicitGameExe,
        EditorConsoleLog? console = null)
    {
        EditorPlayPlan plan = ResolvePlayPlan(projectRoot, in projData, explicitGameExePath, explicitGameExe, Source, LaunchWindowed);
        if (plan.Kind == EditorPlayPlanKind.None)
        {
            EmitMainThreadLog(console, EditorLogLevel.Warn, $"[Play] {plan.Error}");
            return false;
        }

        if (IsActive)
        {
            Stop(console);
        }

        if (!string.IsNullOrEmpty(plan.FallbackNote))
        {
            EmitMainThreadLog(console, EditorLogLevel.Info, $"[Play] {plan.FallbackNote}");
        }

        int sessionId;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            sessionId = Interlocked.Increment(ref _sessionId);
            _lastExitCode = null;
            _activeLabel = plan.DisplayLabel;

            if (plan.Kind == EditorPlayPlanKind.BuildAndRunCsproj)
            {
                EmitMainThreadLog(console, EditorLogLevel.Info, $"[Build] Building '{plan.DisplayLabel}' (Release)...");
                if (!StartProcessLocked(plan.CreateBuildStartInfo(), sessionId, isBuild: true, in plan, EditorPlayState.Building, out string startErr))
                {
                    _state = EditorPlayState.Idle;
                    _activeLabel = string.Empty;
                    EmitMainThreadLog(console, EditorLogLevel.Error, $"[Build] Failed to start dotnet build: {startErr}");
                    return false;
                }

                return true;
            }

            string winNote = plan.LaunchWindowed ? " (--windowed)" : string.Empty;
            EmitMainThreadLog(console, EditorLogLevel.Info, $"[Play] Launching '{plan.TargetPath}'{winNote}...");
            if (!StartProcessLocked(plan.CreateRunStartInfo(), sessionId, isBuild: false, in plan, EditorPlayState.Running, out string runErr))
            {
                _state = EditorPlayState.Idle;
                _activeLabel = string.Empty;
                EmitMainThreadLog(console, EditorLogLevel.Error, $"[Play] Failed to launch '{plan.TargetPath}': {runErr}");
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Internal test hook to exercise live process stdout/stderr streaming, exit handling, and Stop/Dispose cleanly without a GPU game.
    /// </summary>
    internal bool StartCustomCommandForTest(ProcessStartInfo psi, string label, EditorConsoleLog? console = null)
    {
        if (IsActive)
        {
            Stop(console);
        }

        var plan = new EditorPlayPlan(
            EditorPlayPlanKind.RunExecutable,
            psi.FileName,
            psi.WorkingDirectory,
            label,
            launchWindowed: false,
            fallbackNote: string.Empty,
            error: string.Empty);

        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            int sessionId = Interlocked.Increment(ref _sessionId);
            _lastExitCode = null;
            _activeLabel = label;

            if (!StartProcessLocked(psi, sessionId, isBuild: false, in plan, EditorPlayState.Running, out string err))
            {
                _state = EditorPlayState.Idle;
                _activeLabel = string.Empty;
                EmitMainThreadLog(console, EditorLogLevel.Error, $"[Play] Failed to start '{label}': {err}");
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Drains queued background stdout/stderr and lifecycle log lines into <paramref name="console"/> on the main UI thread.
    /// </summary>
    public void Poll(EditorConsoleLog console)
    {
        int dropped = Interlocked.Exchange(ref _droppedLogCount, 0);
        if (dropped > 0)
        {
            console.Warn($"[Play] Dropped {dropped} queued console line(s) (buffer cap {MaxQueuedLogLines}).");
        }

        while (_logQueue.TryDequeue(out QueuedPlayLog entry))
        {
            Interlocked.Decrement(ref _queuedLogCount);
            console.Add(entry.Level, entry.Message);
        }
    }

    /// <summary>
    /// Stops any active build or running game process tree cleanly and returns state to <see cref="EditorPlayState.Idle"/>.
    /// </summary>
    public void Stop(EditorConsoleLog? console = null)
    {
        Process? procToStop;
        EditorPlayState prevState;
        string prevLabel;

        lock (_stateLock)
        {
            Interlocked.Increment(ref _sessionId);
            procToStop = _activeProcess;
            _activeProcess = null;
            prevState = _state;
            prevLabel = _activeLabel;
            _state = EditorPlayState.Idle;
            _activeLabel = string.Empty;
        }

        if (procToStop != null)
        {
            TryKillAndDisposeProcess(procToStop);
        }

        if (prevState != EditorPlayState.Idle)
        {
            string msg = prevState == EditorPlayState.Building
                ? $"[Build] Cancelled build for '{prevLabel}'."
                : $"[Play] Stopped '{prevLabel}'.";
            EmitMainThreadLog(console, EditorLogLevel.Info, msg);
        }
    }

    /// <summary>
    /// Terminates any active build or game process tree and prevents future launches on shutdown.
    /// </summary>
    public void Dispose()
    {
        Process? procToStop;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Interlocked.Increment(ref _sessionId);
            procToStop = _activeProcess;
            _activeProcess = null;
            _state = EditorPlayState.Idle;
            _activeLabel = string.Empty;
        }

        if (procToStop != null)
        {
            TryKillAndDisposeProcess(procToStop);
        }
    }

    private bool StartProcessLocked(
        ProcessStartInfo psi,
        int sessionId,
        bool isBuild,
        in EditorPlayPlan plan,
        EditorPlayState nextState,
        out string error)
    {
        error = string.Empty;
        var proc = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true,
        };

        var stdoutEof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrEof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string prefix = isBuild ? "[Build]" : "[Game]";
        EditorPlayPlan capturedPlan = plan;

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null)
            {
                stdoutEof.TrySetResult(true);
                return;
            }

            if (Volatile.Read(ref _sessionId) != sessionId || string.IsNullOrWhiteSpace(e.Data))
            {
                return;
            }

            EditorLogLevel level = ClassifyOutputLine(e.Data, isErrorStream: false, isBuild);
            EnqueueLog(level, $"{prefix} {e.Data.TrimEnd()}");
        };

        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null)
            {
                stderrEof.TrySetResult(true);
                return;
            }

            if (Volatile.Read(ref _sessionId) != sessionId || string.IsNullOrWhiteSpace(e.Data))
            {
                return;
            }

            EditorLogLevel level = ClassifyOutputLine(e.Data, isErrorStream: true, isBuild);
            EnqueueLog(level, $"{prefix} {e.Data.TrimEnd()}");
        };

        proc.Exited += (_, _) => OnProcessExited(proc, sessionId, isBuild, in capturedPlan, stdoutEof.Task, stderrEof.Task);

        bool started = false;
        try
        {
            if (!proc.Start())
            {
                SafeDisposeProcess(proc);
                error = "Process.Start returned false.";
                return false;
            }

            started = true;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _activeProcess = proc;
            _state = nextState;
            return true;
        }
        catch (Exception ex)
        {
            if (started)
            {
                TryKillAndDisposeProcess(proc);
            }
            else
            {
                SafeDisposeProcess(proc);
            }

            error = ex.Message;
            return false;
        }
    }

    private void OnProcessExited(
        Process proc,
        int sessionId,
        bool isBuild,
        in EditorPlayPlan plan,
        Task stdoutEofTask,
        Task stderrEofTask)
    {
        lock (_stateLock)
        {
            if (_disposed || Volatile.Read(ref _sessionId) != sessionId || !ReferenceEquals(_activeProcess, proc))
            {
                return;
            }
        }

        // Wait briefly off-lock for async stdout/stderr pipe readers to flush final buffered lines
        try
        {
            Task.WaitAll(new[] { stdoutEofTask, stderrEofTask }, OutputFlushTimeoutMs);
        }
        catch
        {
        }

        lock (_stateLock)
        {
            if (_disposed || Volatile.Read(ref _sessionId) != sessionId || !ReferenceEquals(_activeProcess, proc))
            {
                return;
            }

            _activeProcess = null;
            int exitCode = SafeGetExitCode(proc);
            SafeDisposeProcess(proc);
            _lastExitCode = exitCode;

            if (isBuild)
            {
                if (exitCode == 0)
                {
                    string winNote = plan.LaunchWindowed ? " (--windowed)" : string.Empty;
                    EnqueueLog(EditorLogLevel.Info, $"[Build] Build succeeded. Launching '{plan.DisplayLabel}'{winNote}...");

                    if (!StartProcessLocked(plan.CreateRunStartInfo(), sessionId, isBuild: false, in plan, EditorPlayState.Running, out string runErr))
                    {
                        _state = EditorPlayState.Idle;
                        _activeLabel = string.Empty;
                        EnqueueLog(EditorLogLevel.Error, $"[Play] Failed to launch '{plan.DisplayLabel}': {runErr}");
                    }
                }
                else
                {
                    _state = EditorPlayState.Idle;
                    _activeLabel = string.Empty;
                    EnqueueLog(EditorLogLevel.Error, $"[Build] Build failed (exit code {exitCode}).");
                }
            }
            else
            {
                _state = EditorPlayState.Idle;
                _activeLabel = string.Empty;
                EditorLogLevel exitLevel = exitCode == 0 ? EditorLogLevel.Info : EditorLogLevel.Warn;
                EnqueueLog(exitLevel, $"[Play] Game exited (code {exitCode}).");
            }
        }
    }

    private void EnqueueLog(EditorLogLevel level, string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        _logQueue.Enqueue(new QueuedPlayLog(level, message));
        int count = Interlocked.Increment(ref _queuedLogCount);
        while (count > MaxQueuedLogLines && _logQueue.TryDequeue(out _))
        {
            count = Interlocked.Decrement(ref _queuedLogCount);
            Interlocked.Increment(ref _droppedLogCount);
        }
    }

    private void EmitMainThreadLog(EditorConsoleLog? console, EditorLogLevel level, string message)
    {
        if (console != null)
        {
            console.Add(level, message);
        }
        else
        {
            EnqueueLog(level, message);
        }
    }

    internal static EditorLogLevel ClassifyOutputLine(string line, bool isErrorStream, bool isBuild)
    {
        if (isErrorStream)
        {
            if (isBuild &&
                line.Contains(": warning ", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains(": error ", StringComparison.OrdinalIgnoreCase))
            {
                return EditorLogLevel.Warn;
            }

            return EditorLogLevel.Error;
        }

        if (isBuild)
        {
            if (line.Contains(": error ", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Build FAILED", StringComparison.OrdinalIgnoreCase))
            {
                return EditorLogLevel.Error;
            }

            if (line.Contains(": warning ", StringComparison.OrdinalIgnoreCase))
            {
                return EditorLogLevel.Warn;
            }

            return EditorLogLevel.Info;
        }

        if (line.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("[FATAL]", StringComparison.OrdinalIgnoreCase))
        {
            return EditorLogLevel.Error;
        }

        if (line.Contains("[WARN]", StringComparison.OrdinalIgnoreCase))
        {
            return EditorLogLevel.Warn;
        }

        return EditorLogLevel.Info;
    }

    private static bool TryResolveRunnableExecutable(
        string fullRoot,
        in BringProjectData projData,
        string? explicitGameExePath,
        out string exePath)
    {
        exePath = string.Empty;
        if (!string.IsNullOrWhiteSpace(explicitGameExePath) &&
            BringProjectSystem.TryResolveProjectPath(fullRoot, explicitGameExePath.AsSpan(), out string resolvedExplicit) &&
            File.Exists(resolvedExplicit) &&
            BringProjectSystem.IsPlatformRunnableFile(resolvedExplicit))
        {
            exePath = resolvedExplicit;
            return true;
        }

        return BringProjectSystem.TryDetectGameExecutable(fullRoot, in projData, out exePath);
    }

    private static int SafeGetExitCode(Process proc)
    {
        try
        {
            return proc.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static void TryKillAndDisposeProcess(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(StopWaitTimeoutMs);
            }
        }
        catch
        {
        }
        finally
        {
            SafeDisposeProcess(proc);
        }
    }

    private static void SafeDisposeProcess(Process proc)
    {
        try
        {
            proc.Dispose();
        }
        catch
        {
        }
    }
}
