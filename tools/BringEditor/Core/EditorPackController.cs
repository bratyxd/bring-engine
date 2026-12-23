using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BringEditor.Core;

public enum EditorPackOutcome : byte
{
    None = 0,
    Succeeded = 1,
    Failed = 2,
    Cancelled = 3,
}

public readonly struct EditorPackJob
{
    public readonly string BundleName;
    public readonly string InputDir;
    public readonly string OutputPackPath;

    public EditorPackJob(string bundleName, string inputDir, string outputPackPath)
    {
        BundleName = bundleName;
        InputDir = inputDir;
        OutputPackPath = outputPackPath;
    }
}

/// <summary>
/// Hardcoded Unreal-style content packer controller for Bring Editor.
/// Discovers bundle folders under required <c>raw_assets/</c> and runs <c>BringPacker</c>
/// asynchronously to emit top-level <c>bundles/&lt;bundle&gt;.bpack</c>, streaming stdout/stderr
/// to <see cref="EditorConsoleLog"/> via a bounded lock-free queue.
/// </summary>
public sealed class EditorPackController
{
    public const string RawAssetsFolderName = "raw_assets";
    public const string AssetsFolderName = "assets";
    public const string BundlesFolderName = "bundles";
    public const string DefaultBundleName = "common";

    public const int MaxQueuedLogLines = 1024;
    private const int DisposeJoinTimeoutMs = 2000;
    private const int CancelWaitTimeoutMs = 1500;
    private const int OutputFlushTimeoutMs = 2000;

    private static readonly string[] s_ignoredSubdirs = { "bin", "obj", ".git", ".vs", "dist", "node_modules" };
    private static readonly StringComparer s_pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private readonly struct QueuedPackLog
    {
        public readonly EditorLogLevel Level;
        public readonly string Message;

        public QueuedPackLog(EditorLogLevel level, string message)
        {
            Level = level;
            Message = message;
        }
    }

    private readonly object _stateLock = new();
    private readonly object _processLock = new();
    private readonly ConcurrentQueue<QueuedPackLog> _logQueue = new();

    private bool _isPacking;
    private bool _cancelRequested;
    private bool _disposed;
    private bool _completionPending;
    private bool _completedAnySuccess;
    private EditorPackOutcome _completedOutcome;
    private int _completedBundles;
    private int _totalBundles;
    private string _currentBundle = string.Empty;
    private int _staleBundleCount;
    private string _staleBundlesSummary = string.Empty;
    private Process? _activeProcess;
    private Thread? _workerThread;

    private int _queuedLogCount;
    private int _droppedLogCount;

    public bool IsPacking
    {
        get
        {
            lock (_stateLock)
            {
                return _isPacking;
            }
        }
    }

    public string StatusLabel
    {
        get
        {
            lock (_stateLock)
            {
                if (!_isPacking)
                {
                    return "Pack";
                }

                if (_totalBundles > 1)
                {
                    return $"Packing ({Math.Min(_completedBundles + 1, _totalBundles)}/{_totalBundles})...";
                }

                return "Packing...";
            }
        }
    }

    public string CurrentBundle
    {
        get
        {
            lock (_stateLock)
            {
                return _currentBundle;
            }
        }
    }

    public float Progress
    {
        get
        {
            lock (_stateLock)
            {
                if (!_isPacking || _totalBundles <= 0)
                {
                    return 0f;
                }

                return Math.Clamp((float)_completedBundles / _totalBundles, 0f, 1f);
            }
        }
    }

    public int StaleBundleCount
    {
        get
        {
            lock (_stateLock)
            {
                return _staleBundleCount;
            }
        }
    }

    public bool HasStaleBundles => StaleBundleCount > 0;

    public string StaleBundlesSummary
    {
        get
        {
            lock (_stateLock)
            {
                return _staleBundlesSummary;
            }
        }
    }

    public void RefreshStaleStatus(string projectRoot)
    {
        List<EditorPackJob> staleJobs = ResolveStalePackJobs(projectRoot, out _, out _, out string err);
        int count = string.IsNullOrEmpty(err) ? staleJobs.Count : 0;
        string summary = count > 0 ? FormatBundleSummary(staleJobs) : string.Empty;

        lock (_stateLock)
        {
            _staleBundleCount = count;
            _staleBundlesSummary = summary;
        }
    }

    /// <summary>
    /// Returns <c>true</c> if the target <c>.bpack</c> is missing, empty, unreadable, or older than
    /// any non-ignored file or directory inside <see cref="EditorPackJob.InputDir"/>.
    /// </summary>
    public static bool IsJobStale(in EditorPackJob job)
    {
        if (string.IsNullOrWhiteSpace(job.OutputPackPath) || string.IsNullOrWhiteSpace(job.InputDir))
        {
            return true;
        }

        try
        {
            if (!File.Exists(job.OutputPackPath))
            {
                return true;
            }

            var outInfo = new FileInfo(job.OutputPackPath);
            if (outInfo.Length == 0)
            {
                return true;
            }

            if (!Directory.Exists(job.InputDir))
            {
                return true;
            }

            DateTime outWriteUtc = File.GetLastWriteTimeUtc(job.OutputPackPath);
            if (Directory.GetLastWriteTimeUtc(job.InputDir) > outWriteUtc)
            {
                return true;
            }

            return HasNewerInputRecursive(job.InputDir, outWriteUtc, depth: 0);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Resolves only stale bundle pack jobs under <c>&lt;projectRoot&gt;/raw_assets/</c>.
    /// Missing or empty scaffolded <c>raw_assets/</c> returns an empty list with empty <paramref name="error"/>.
    /// </summary>
    public static List<EditorPackJob> ResolveStalePackJobs(
        string projectRoot,
        out bool hasRawAssetsDir,
        out List<string> warnings,
        out string error)
    {
        warnings = new List<string>();
        error = string.Empty;
        hasRawAssetsDir = false;
        var staleJobs = new List<EditorPackJob>();

        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return staleJobs;
        }

        List<EditorPackJob> allJobs = ResolvePackJobsCore(
            projectRoot,
            out hasRawAssetsDir,
            out bool emptyRawAssets,
            out warnings,
            out string resolveError);

        if (!hasRawAssetsDir || emptyRawAssets)
        {
            return staleJobs;
        }

        if (!string.IsNullOrEmpty(resolveError))
        {
            error = resolveError;
            return staleJobs;
        }

        for (int i = 0; i < allJobs.Count; i++)
        {
            EditorPackJob job = allJobs[i];
            if (IsJobStale(in job))
            {
                staleJobs.Add(job);
            }
        }

        return staleJobs;
    }

    /// <summary>
    /// Resolves canonical bundle pack jobs strictly from <c>&lt;projectRoot&gt;/raw_assets/</c>
    /// into top-level <c>&lt;projectRoot&gt;/bundles/&lt;bundle&gt;.bpack</c>.
    /// </summary>
    public static List<EditorPackJob> ResolvePackJobs(string projectRoot, out List<string> warnings, out string error)
    {
        return ResolvePackJobsCore(projectRoot, out _, out _, out warnings, out error);
    }

    private static List<EditorPackJob> ResolvePackJobsCore(
        string projectRoot,
        out bool hasRawAssetsDir,
        out bool emptyRawAssets,
        out List<string> warnings,
        out string error)
    {
        hasRawAssetsDir = false;
        emptyRawAssets = false;
        warnings = new List<string>();
        error = string.Empty;
        var jobs = new List<EditorPackJob>();

        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            error = "Project root is empty.";
            return jobs;
        }

        string fullRoot = Path.GetFullPath(projectRoot);
        string rawRoot = Path.Combine(fullRoot, RawAssetsFolderName);
        if (!Directory.Exists(rawRoot))
        {
            error = $"Required '{RawAssetsFolderName}/' folder not found under '{fullRoot}'. Create '{RawAssetsFolderName}/{DefaultBundleName}/' for raw textures, 3D models, fonts, and audio.";
            return jobs;
        }

        hasRawAssetsDir = true;
        string bundlesOutDir = Path.Combine(fullRoot, BundlesFolderName);

        // Single-bundle root mode when raw_assets/pack.json exists directly at root.
        if (File.Exists(Path.Combine(rawRoot, "pack.json")))
        {
            jobs.Add(new EditorPackJob(
                DefaultBundleName,
                rawRoot,
                Path.Combine(bundlesOutDir, DefaultBundleName + ".bpack")));
            return jobs;
        }

        // Standard multi-bundle mode: each direct non-empty subfolder raw_assets/<bundle>/ -> bundles/<bundle>.bpack
        string[] rawSubdirs;
        try
        {
            rawSubdirs = Directory.GetDirectories(rawRoot);
        }
        catch (Exception ex)
        {
            error = $"Failed to scan '{rawRoot}': {ex.Message}";
            return jobs;
        }

        Array.Sort(rawSubdirs, static (a, b) =>
        {
            string na = Path.GetFileName(a);
            string nb = Path.GetFileName(b);
            int cmp = string.Compare(na, nb, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : s_pathComparer.Compare(na, nb);
        });

        for (int i = 0; i < rawSubdirs.Length; i++)
        {
            string subDir = rawSubdirs[i];
            string bundleName = Path.GetFileName(subDir);
            if (string.IsNullOrWhiteSpace(bundleName) || IsIgnoredDirectoryName(bundleName))
            {
                continue;
            }

            if (DirectoryContainsPackableContent(subDir))
            {
                jobs.Add(new EditorPackJob(
                    bundleName,
                    subDir,
                    Path.Combine(bundlesOutDir, bundleName + ".bpack")));
            }
        }

        bool hasRootFiles = DirectoryHasDirectNonIgnoredFiles(rawRoot);
        if (jobs.Count > 0)
        {
            if (hasRootFiles)
            {
                warnings.Add($"Loose file(s) directly inside '{RawAssetsFolderName}/' were skipped because bundle subfolders exist. Move them into a bundle folder such as '{RawAssetsFolderName}/{DefaultBundleName}/'.");
            }

            return jobs;
        }

        if (hasRootFiles)
        {
            jobs.Add(new EditorPackJob(
                DefaultBundleName,
                rawRoot,
                Path.Combine(bundlesOutDir, DefaultBundleName + ".bpack")));
            return jobs;
        }

        emptyRawAssets = true;
        error = $"No packable files found under '{rawRoot}'. Place raw textures, models, fonts, or audio inside '{RawAssetsFolderName}/{DefaultBundleName}/'.";
        return jobs;
    }

    public static bool ResolveBringPackerTool(string projectRoot, string baseDirectory, out string toolPath, out bool isCsproj, out string error)
    {
        toolPath = string.Empty;
        isCsproj = false;
        error = string.Empty;

        string exeName = OperatingSystem.IsWindows() ? "BringPacker.exe" : "BringPacker";
        if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            string siblingPacker = Path.Combine(baseDirectory, exeName);
            if (File.Exists(siblingPacker))
            {
                toolPath = siblingPacker;
                isCsproj = false;
                return true;
            }
        }

        string? packerProj = FindBringPackerProject(projectRoot) ?? FindBringPackerProject(baseDirectory);
        if (!string.IsNullOrEmpty(packerProj))
        {
            toolPath = packerProj;
            isCsproj = true;
            return true;
        }

        error = $"BringPacker executable not found beside '{baseDirectory}' and tools/BringPacker/BringPacker.csproj not found in ancestor directories of '{projectRoot}'.";
        return false;
    }

    public bool StartPackAll(string projectRoot, EditorConsoleLog console)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (_isPacking)
            {
                console.Warn("[Pack] Packing is already in progress.");
                return false;
            }
        }

        List<EditorPackJob> jobs = ResolvePackJobs(projectRoot, out List<string> warnings, out string resolveError);
        for (int i = 0; i < warnings.Count; i++)
        {
            console.Warn($"[Pack] {warnings[i]}");
        }

        if (!string.IsNullOrEmpty(resolveError) || jobs.Count == 0)
        {
            console.Error($"[Pack] {(string.IsNullOrEmpty(resolveError) ? "No bundles to pack." : resolveError)}");
            return false;
        }

        return StartPackJobsCore(projectRoot, jobs, console, isStaleOnly: false, out _);
    }

    public bool StartPackStale(string projectRoot, EditorConsoleLog console, out int staleCount, out string error)
    {
        staleCount = 0;
        error = string.Empty;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (_isPacking)
            {
                console.Warn("[Pack] Packing is already in progress.");
                return false;
            }
        }

        List<EditorPackJob> staleJobs = ResolveStalePackJobs(projectRoot, out _, out List<string> warnings, out string resolveError);
        for (int i = 0; i < warnings.Count; i++)
        {
            console.Warn($"[Pack] {warnings[i]}");
        }

        if (!string.IsNullOrEmpty(resolveError))
        {
            error = resolveError;
            console.Error($"[Pack] {error}");
            return false;
        }

        string staleSummary = staleJobs.Count > 0 ? FormatBundleSummary(staleJobs) : string.Empty;
        lock (_stateLock)
        {
            _staleBundleCount = staleJobs.Count;
            _staleBundlesSummary = staleSummary;
        }

        if (staleJobs.Count == 0)
        {
            staleCount = 0;
            return false;
        }

        staleCount = staleJobs.Count;
        return StartPackJobsCore(projectRoot, staleJobs, console, isStaleOnly: true, out error);
    }

    private bool StartPackJobsCore(
        string projectRoot,
        List<EditorPackJob> jobs,
        EditorConsoleLog console,
        bool isStaleOnly,
        out string error)
    {
        error = string.Empty;

        if (!ResolveBringPackerTool(projectRoot, AppContext.BaseDirectory, out string toolPath, out bool isCsproj, out string toolError))
        {
            error = toolError;
            if (isStaleOnly)
            {
                console.Error($"[Pack] {toolError}");
            }
            else
            {
                console.Warn($"[Pack] {toolError}");
            }

            return false;
        }

        string fullRoot = Path.GetFullPath(projectRoot);
        string bundlesOutDir = Path.Combine(fullRoot, BundlesFolderName);
        try
        {
            Directory.CreateDirectory(bundlesOutDir);
        }
        catch (Exception ex)
        {
            error = $"Failed to create '{bundlesOutDir}': {ex.Message}";
            console.Error($"[Pack] {error}");
            return false;
        }

        lock (_stateLock)
        {
            if (_disposed || _isPacking)
            {
                return false;
            }

            _isPacking = true;
            _cancelRequested = false;
            _completionPending = false;
            _completedAnySuccess = false;
            _completedOutcome = EditorPackOutcome.None;
            _completedBundles = 0;
            _totalBundles = jobs.Count;
            _currentBundle = jobs[0].BundleName;

            var worker = new Thread(() => RunPackWorker(fullRoot, jobs, toolPath, isCsproj))
            {
                Name = "BringEditor.PackWorker",
                IsBackground = true,
            };
            _workerThread = worker;
            if (isStaleOnly)
            {
                console.Info($"[Pack] Auto-packing {jobs.Count} stale bundle(s): {FormatBundleSummary(jobs)}...");
            }
            else
            {
                console.Info($"[Pack] Packing {jobs.Count} bundle(s) from '{RawAssetsFolderName}/' -> '{BundlesFolderName}/'...");
            }

            worker.Start();
            return true;
        }
    }

    internal bool StartCustomStageForTest(
        EditorPackJob job,
        ProcessStartInfo psiForTmpPath,
        EditorConsoleLog console,
        ManualResetEventSlim? releaseGate = null)
    {
        lock (_stateLock)
        {
            if (_disposed || _isPacking)
            {
                return false;
            }

            _isPacking = true;
            _cancelRequested = false;
            _completionPending = false;
            _completedAnySuccess = false;
            _completedOutcome = EditorPackOutcome.None;
            _completedBundles = 0;
            _totalBundles = 1;
            _currentBundle = job.BundleName;

            var worker = new Thread(() => RunCustomStageWorkerForTest(job, psiForTmpPath, releaseGate))
            {
                Name = "BringEditor.PackWorkerTest",
                IsBackground = true,
            };
            _workerThread = worker;
            console.Info($"[Pack] Starting test stage for '{job.BundleName}'...");
            worker.Start();
            return true;
        }
    }

    public void Poll(EditorConsoleLog console, out bool shouldRefreshAssets)
    {
        Poll(console, out shouldRefreshAssets, out _);
    }

    public void Poll(EditorConsoleLog console, out bool shouldRefreshAssets, out EditorPackOutcome completedOutcome)
    {
        shouldRefreshAssets = false;
        completedOutcome = EditorPackOutcome.None;

        int dropped = Interlocked.Exchange(ref _droppedLogCount, 0);

        while (_logQueue.TryDequeue(out QueuedPackLog entry))
        {
            Interlocked.Decrement(ref _queuedLogCount);
            console.Add(entry.Level, entry.Message);
        }

        if (dropped > 0)
        {
            console.Warn($"[Pack] Dropped {dropped} queued log line(s) (buffer cap {MaxQueuedLogLines}).");
        }

        lock (_stateLock)
        {
            if (_completionPending)
            {
                _completionPending = false;
                shouldRefreshAssets = _completedAnySuccess;
                completedOutcome = _completedOutcome;
                _completedAnySuccess = false;
                _completedOutcome = EditorPackOutcome.None;
            }
        }
    }

    internal void SimulateCompletionForTest(EditorPackOutcome outcome, bool anySuccess)
    {
        lock (_stateLock)
        {
            _completionPending = true;
            _completedAnySuccess = anySuccess;
            _completedOutcome = outcome;
        }
    }

    public void Cancel()
    {
        lock (_stateLock)
        {
            if (!_isPacking)
            {
                return;
            }

            _cancelRequested = true;
        }

        lock (_processLock)
        {
            TryKillProcessTree(_activeProcess);
        }
    }

    public void Dispose()
    {
        Thread? worker;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cancelRequested = true;
            worker = _workerThread;
        }

        lock (_processLock)
        {
            TryKillProcessTree(_activeProcess);
        }

        if (worker != null && worker.IsAlive && worker != Thread.CurrentThread)
        {
            try
            {
                worker.Join(DisposeJoinTimeoutMs);
            }
            catch
            {
            }
        }
    }

    private void RunCustomStageWorkerForTest(
        EditorPackJob job,
        ProcessStartInfo psiForTmpPath,
        ManualResetEventSlim? releaseGate)
    {
        bool succeeded = false;
        bool cancelled = false;
        try
        {
            if (releaseGate != null)
            {
                try
                {
                    while (!releaseGate.Wait(20) && !IsCancelledOrDisposed())
                    {
                    }
                }
                catch (ObjectDisposedException)
                {
                }

                if (IsCancelledOrDisposed())
                {
                    cancelled = true;
                    return;
                }
            }

            string tmpOutputPath = job.OutputPackPath + ".tmp";
            succeeded = RunStagedBundleJob(in job, tmpOutputPath, psiForTmpPath, out int exitCode, out cancelled);
            if (!succeeded && !cancelled)
            {
                EnqueueLog(EditorLogLevel.Error, $"[Pack] Bundle '{job.BundleName}' failed with exit code {exitCode}.");
            }
        }
        finally
        {
            if (cancelled)
            {
                EnqueueLog(EditorLogLevel.Warn, $"[Pack] Cancelled ({(succeeded ? 1 : 0)}/1 bundle(s) packed).");
            }
            else if (succeeded)
            {
                EnqueueLog(EditorLogLevel.Info, $"[Pack] Finished: packed 1/1 bundle(s) into '{BundlesFolderName}/'.");
            }
            else
            {
                EnqueueLog(EditorLogLevel.Error, "[Pack] Finished with errors: 0 succeeded, 1 failed.");
            }

            lock (_stateLock)
            {
                _isPacking = false;
                _currentBundle = string.Empty;
                _completedBundles = succeeded ? 1 : 0;
                _workerThread = null;
                _completionPending = true;
                _completedAnySuccess = succeeded;
                _completedOutcome = cancelled
                    ? EditorPackOutcome.Cancelled
                    : (succeeded ? EditorPackOutcome.Succeeded : EditorPackOutcome.Failed);
            }
        }
    }

    private void RunPackWorker(string projectRoot, List<EditorPackJob> jobs, string toolPath, bool isCsproj)
    {
        int succeeded = 0;
        int failed = 0;
        bool cancelled = false;

        try
        {
            bool useNoBuild = false;
            if (isCsproj && jobs.Count > 1)
            {
                EnqueueLog(EditorLogLevel.Info, "[Pack] Building BringPacker (Release) once for multi-bundle run...");
                ProcessStartInfo buildPsi = CreateRedirectedStartInfo("dotnet", projectRoot);
                buildPsi.ArgumentList.Add("build");
                buildPsi.ArgumentList.Add(toolPath);
                buildPsi.ArgumentList.Add("-c");
                buildPsi.ArgumentList.Add("Release");
                buildPsi.ArgumentList.Add("--nologo");
                buildPsi.ArgumentList.Add("--disable-build-servers");
                buildPsi.ArgumentList.Add("-nr:false");

                if (!RunProcessAndStream(buildPsi, "BringPacker build", out int buildExit, out cancelled))
                {
                    if (!cancelled)
                    {
                        EnqueueLog(EditorLogLevel.Error, $"[Pack] Failed to build BringPacker (exit {buildExit}).");
                    }

                    failed = jobs.Count;
                    return;
                }

                useNoBuild = true;
            }

            for (int i = 0; i < jobs.Count; i++)
            {
                if (IsCancelledOrDisposed())
                {
                    cancelled = true;
                    break;
                }

                EditorPackJob job = jobs[i];
                lock (_stateLock)
                {
                    _currentBundle = job.BundleName;
                }

                string relIn = Path.GetRelativePath(projectRoot, job.InputDir).Replace('\\', '/');
                string relOut = Path.GetRelativePath(projectRoot, job.OutputPackPath).Replace('\\', '/');
                EnqueueLog(EditorLogLevel.Info, $"[Pack] ({i + 1}/{jobs.Count}) Packing '{job.BundleName}': {relIn} -> {relOut}");

                string tmpOutputPath = job.OutputPackPath + ".tmp";
                ProcessStartInfo psi = BuildPackerStartInfo(projectRoot, toolPath, isCsproj, useNoBuild, job.InputDir, tmpOutputPath);
                if (RunStagedBundleJob(in job, tmpOutputPath, psi, out int exitCode, out bool jobCancelled))
                {
                    succeeded++;
                }
                else if (jobCancelled)
                {
                    cancelled = true;
                    break;
                }
                else
                {
                    failed++;
                    EnqueueLog(EditorLogLevel.Error, $"[Pack] Bundle '{job.BundleName}' failed with exit code {exitCode}.");
                }

                lock (_stateLock)
                {
                    _completedBundles = i + 1;
                }
            }
        }
        catch (Exception ex)
        {
            failed++;
            EnqueueLog(EditorLogLevel.Error, $"[Pack] Unexpected packer error: {ex.Message}");
        }
        finally
        {
            if (cancelled)
            {
                EnqueueLog(EditorLogLevel.Warn, $"[Pack] Cancelled ({succeeded}/{jobs.Count} bundle(s) packed).");
            }
            else if (failed == 0)
            {
                EnqueueLog(EditorLogLevel.Info, $"[Pack] Finished: packed {succeeded}/{jobs.Count} bundle(s) into '{BundlesFolderName}/'.");
            }
            else
            {
                EnqueueLog(EditorLogLevel.Error, $"[Pack] Finished with errors: {succeeded} succeeded, {failed} failed.");
            }

            lock (_stateLock)
            {
                _isPacking = false;
                _currentBundle = string.Empty;
                _workerThread = null;
                _completionPending = true;
                _completedAnySuccess = succeeded > 0;
                _completedOutcome = cancelled
                    ? EditorPackOutcome.Cancelled
                    : (failed == 0 && succeeded == jobs.Count ? EditorPackOutcome.Succeeded : EditorPackOutcome.Failed);
            }
        }
    }

    private bool RunStagedBundleJob(
        in EditorPackJob job,
        string tmpOutputPath,
        ProcessStartInfo psi,
        out int exitCode,
        out bool jobCancelled)
    {
        exitCode = -1;
        jobCancelled = false;

        try
        {
            string? outDir = Path.GetDirectoryName(job.OutputPackPath);
            if (!string.IsNullOrEmpty(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            TryDeleteFileBestEffort(tmpOutputPath);

            if (!RunProcessAndStream(psi, job.BundleName, out exitCode, out jobCancelled))
            {
                return false;
            }

            if (IsCancelledOrDisposed())
            {
                jobCancelled = true;
                return false;
            }

            if (!File.Exists(tmpOutputPath))
            {
                EnqueueLog(EditorLogLevel.Error, $"[Pack] Bundle '{job.BundleName}' completed without writing staged file '{Path.GetFileName(tmpOutputPath)}'.");
                return false;
            }

            File.Move(tmpOutputPath, job.OutputPackPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            jobCancelled = IsCancelledOrDisposed();
            if (!jobCancelled)
            {
                EnqueueLog(EditorLogLevel.Error, $"[Pack] Bundle '{job.BundleName}' staging failed: {ex.Message}");
            }

            return false;
        }
        finally
        {
            TryDeleteFileBestEffort(tmpOutputPath);
        }
    }

    private bool RunProcessAndStream(ProcessStartInfo psi, string label, out int exitCode, out bool cancelled)
    {
        exitCode = -1;
        cancelled = false;

        if (IsCancelledOrDisposed())
        {
            cancelled = true;
            return false;
        }

        var proc = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = false,
        };

        var stdoutEof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrEof = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null)
            {
                stdoutEof.TrySetResult(true);
                return;
            }

            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                EditorLogLevel level = ClassifyPackOutputLine(e.Data, isErrorStream: false);
                EnqueueLog(level, $"[Pack:{label}] {e.Data.TrimEnd()}");
            }
        };

        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null)
            {
                stderrEof.TrySetResult(true);
                return;
            }

            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                EditorLogLevel level = ClassifyPackOutputLine(e.Data, isErrorStream: true);
                EnqueueLog(level, $"[Pack:{label}] {e.Data.TrimEnd()}");
            }
        };

        try
        {
            lock (_processLock)
            {
                if (IsCancelledOrDisposed())
                {
                    cancelled = true;
                    return false;
                }

                if (!proc.Start())
                {
                    EnqueueLog(EditorLogLevel.Error, $"[Pack:{label}] Failed to start process '{psi.FileName}'.");
                    return false;
                }

                _activeProcess = proc;
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            while (!proc.WaitForExit(100))
            {
                if (IsCancelledOrDisposed())
                {
                    lock (_processLock)
                    {
                        TryKillProcessTree(_activeProcess);
                    }

                    proc.WaitForExit(CancelWaitTimeoutMs);
                    break;
                }
            }

            // Wait briefly for async stdout/stderr pipe readers to flush final buffered lines before disposing proc
            try
            {
                Task.WhenAll(stdoutEof.Task, stderrEof.Task).Wait(OutputFlushTimeoutMs);
            }
            catch
            {
            }

            cancelled = IsCancelledOrDisposed();
            exitCode = cancelled ? -1 : SafeGetExitCode(proc);
            return !cancelled && exitCode == 0;
        }
        catch (Exception ex)
        {
            cancelled = IsCancelledOrDisposed();
            if (!cancelled)
            {
                EnqueueLog(EditorLogLevel.Error, $"[Pack:{label}] Process error: {ex.Message}");
            }

            return false;
        }
        finally
        {
            lock (_processLock)
            {
                if (ReferenceEquals(_activeProcess, proc))
                {
                    _activeProcess = null;
                }

                SafeDisposeProcess(proc);
            }
        }
    }

    private static ProcessStartInfo BuildPackerStartInfo(
        string projectRoot,
        string toolPath,
        bool isCsproj,
        bool useNoBuild,
        string inputDir,
        string outputPackPath)
    {
        ProcessStartInfo psi;
        if (!isCsproj)
        {
            psi = CreateRedirectedStartInfo(toolPath, projectRoot);
        }
        else
        {
            psi = CreateRedirectedStartInfo("dotnet", projectRoot);
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("--disable-build-servers");
            if (useNoBuild)
            {
                psi.ArgumentList.Add("--no-build");
            }

            psi.ArgumentList.Add("--project");
            psi.ArgumentList.Add(toolPath);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("Release");
            psi.ArgumentList.Add("--");
        }

        psi.ArgumentList.Add("--input");
        psi.ArgumentList.Add(inputDir);
        psi.ArgumentList.Add("--output");
        psi.ArgumentList.Add(outputPackPath);
        return psi;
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

    internal static EditorLogLevel ClassifyPackOutputLine(string line, bool isErrorStream)
    {
        if (isErrorStream)
        {
            if ((line.Contains(": warning ", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("[BringPacker] WARN", StringComparison.OrdinalIgnoreCase)) &&
                !line.Contains(": error ", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("[BringPacker] ERROR", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("[BringPacker] FAIL", StringComparison.OrdinalIgnoreCase))
            {
                return EditorLogLevel.Warn;
            }

            return EditorLogLevel.Error;
        }

        if (line.Contains(": error ", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("[BringPacker] ERROR", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("[BringPacker] FAIL", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Build FAILED", StringComparison.OrdinalIgnoreCase))
        {
            return EditorLogLevel.Error;
        }

        if (line.Contains(": warning ", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("[BringPacker] WARN", StringComparison.OrdinalIgnoreCase))
        {
            return EditorLogLevel.Warn;
        }

        return EditorLogLevel.Info;
    }

    private bool IsCancelledOrDisposed()
    {
        lock (_stateLock)
        {
            return _cancelRequested || _disposed;
        }
    }

    internal void EnqueueLog(EditorLogLevel level, string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        _logQueue.Enqueue(new QueuedPackLog(level, message));
        int count = Interlocked.Increment(ref _queuedLogCount);
        while (count > MaxQueuedLogLines && _logQueue.TryDequeue(out _))
        {
            count = Interlocked.Decrement(ref _queuedLogCount);
            Interlocked.Increment(ref _droppedLogCount);
        }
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

    private static void TryDeleteFileBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void TryKillProcessTree(Process? proc)
    {
        if (proc == null)
        {
            return;
        }

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private static string FormatBundleSummary(List<EditorPackJob> jobs)
    {
        if (jobs.Count == 0)
        {
            return string.Empty;
        }

        if (jobs.Count == 1)
        {
            return jobs[0].BundleName;
        }

        int shown = Math.Min(3, jobs.Count);
        var sb = new StringBuilder(64);
        for (int i = 0; i < shown; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append(jobs[i].BundleName);
        }

        if (jobs.Count > shown)
        {
            sb.Append($" (+{jobs.Count - shown} more)");
        }

        return sb.ToString();
    }

    private static bool HasNewerInputRecursive(string dir, DateTime outWriteUtc, int depth)
    {
        if (depth > 8)
        {
            return false;
        }

        foreach (string file in Directory.EnumerateFiles(dir))
        {
            string name = Path.GetFileName(file);
            if (IsIgnoredLooseFile(name))
            {
                continue;
            }

            if (File.GetLastWriteTimeUtc(file) > outWriteUtc)
            {
                return true;
            }
        }

        foreach (string sub in Directory.EnumerateDirectories(dir))
        {
            string name = Path.GetFileName(sub);
            if (IsIgnoredDirectoryName(name))
            {
                continue;
            }

            if (Directory.GetLastWriteTimeUtc(sub) > outWriteUtc)
            {
                return true;
            }

            if (HasNewerInputRecursive(sub, outWriteUtc, depth + 1))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsIgnoredDirectoryName(string dirName)
    {
        if (dirName.StartsWith('.'))
        {
            return true;
        }

        for (int i = 0; i < s_ignoredSubdirs.Length; i++)
        {
            if (string.Equals(dirName, s_ignoredSubdirs[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsIgnoredLooseFile(string fileName)
    {
        return fileName.StartsWith('.') ||
               string.Equals(fileName, "Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fileName, "desktop.ini", StringComparison.OrdinalIgnoreCase);
    }

    private static bool DirectoryHasDirectNonIgnoredFiles(string dir)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(file);
                if (!IsIgnoredLooseFile(name))
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool DirectoryContainsPackableContent(string dir, int depth = 0)
    {
        if (depth > 8)
        {
            return false;
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(file);
                if (!IsIgnoredLooseFile(name))
                {
                    return true;
                }
            }

            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                string name = Path.GetFileName(sub);
                if (IsIgnoredDirectoryName(name))
                {
                    continue;
                }

                if (DirectoryContainsPackableContent(sub, depth + 1))
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private static string? FindBringPackerProject(string? startDir)
    {
        if (string.IsNullOrWhiteSpace(startDir))
        {
            return null;
        }

        try
        {
            DirectoryInfo? dir = new DirectoryInfo(Path.GetFullPath(startDir));
            for (int depth = 0; depth < 8 && dir != null; depth++)
            {
                string candidate = Path.Combine(dir.FullName, "tools", "BringPacker", "BringPacker.csproj");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = dir.Parent;
            }
        }
        catch
        {
        }

        return null;
    }
}
