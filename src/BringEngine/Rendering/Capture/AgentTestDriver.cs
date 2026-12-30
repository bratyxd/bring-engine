using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;
using BringEngine.Rendering.Gpu;
using BringEngine.Simulation.Input;

namespace BringEngine.Rendering.Capture;

/// <summary>
/// Canonical environment variable names supported by <see cref="AgentCaptureSystem.ParseArgsAndEnv"/>.
/// CLI flags always take precedence over environment variables.
/// </summary>
public static class AgentCaptureEnvVars
{
    public const string Script = "BRING_CAPTURE_SCRIPT";
    public const string Screenshot = "BRING_CAPTURE_SCREENSHOT";
    public const string ScreenshotFrame = "BRING_CAPTURE_SCREENSHOT_FRAME";
    public const string Video = "BRING_CAPTURE_VIDEO";
    public const string Seconds = "BRING_CAPTURE_SECONDS";
    public const string Fps = "BRING_CAPTURE_FPS";
    public const string Width = "BRING_CAPTURE_WIDTH";
    public const string Height = "BRING_CAPTURE_HEIGHT";
    public const string Offscreen = "BRING_CAPTURE_OFFSCREEN";
    public const string OutputDir = "BRING_CAPTURE_OUT_DIR";
    public const string RecordInput = "BRING_CAPTURE_RECORD_INPUT";
    public const string ReplayInput = "BRING_CAPTURE_REPLAY_INPUT";
    public const string ExitAfterFrames = "BRING_CAPTURE_EXIT_AFTER_FRAMES";
    public const string Deterministic = "BRING_CAPTURE_DETERMINISTIC";
}

/// <summary>
/// Unmanaged CLI + environment variable configuration for automated AI-agent screenshots,
/// gameplay video recording, input recording/replay, and scripted test runs.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct AgentCaptureConfig
{
    public FixedString256 ScriptPath;
    public FixedString256 ScreenshotPath;
    public int ScreenshotFrame;
    public FixedString256 VideoPath;
    public float RecordSeconds;
    public int RecordFps;
    public uint CaptureWidth;
    public uint CaptureHeight;
    public FixedString256 OutputDir;
    public FixedString256 RecordInputPath;
    public FixedString256 ReplayInputPath;
    public int ExitAfterFrames;
    public ulong Seed;
    public int FixedFps;
    public byte CaptureOffscreen;
    public byte DeterministicFixedStep;
    public byte HasExplicitScreenshotFrame;
    public byte HasExplicitRecordSeconds;
    public byte HasExplicitExitAfterFrames;
    public byte HasExplicitOffscreen;
    public byte HasExplicitDeterministic;

    public readonly bool IsAnyCaptureFeatureActive =>
        ScriptPath.Length > 0 ||
        ScreenshotPath.Length > 0 ||
        VideoPath.Length > 0 ||
        RecordInputPath.Length > 0 ||
        ReplayInputPath.Length > 0 ||
        ExitAfterFrames > 0;

    public readonly bool ShouldUseDeterministicFixedStep =>
        HasExplicitDeterministic != 0
            ? DeterministicFixedStep != 0
            : (DeterministicFixedStep != 0 ||
               ScriptPath.Length > 0 ||
               ReplayInputPath.Length > 0 ||
               ScreenshotPath.Length > 0 ||
               VideoPath.Length > 0);

    public static AgentCaptureConfig Default => new AgentCaptureConfig
    {
        ScreenshotFrame = 30,
        RecordSeconds = 3.0f,
        RecordFps = VideoRecordOptions.DefaultFps,
        CaptureWidth = 0u,
        CaptureHeight = 0u,
        ExitAfterFrames = 0,
        Seed = 0UL,
        FixedFps = 60,
        CaptureOffscreen = 0,
        DeterministicFixedStep = 0,
    };
}

public enum AgentScriptActionKind : byte
{
    Wait = 0,
    KeyDown = 1,
    KeyUp = 2,
    KeyHold = 3,
    MouseMove = 4,
    MouseDown = 5,
    MouseUp = 6,
    MouseClick = 7,
    MouseWheel = 8,
    GamepadButton = 9,
    GamepadDown = 10,
    GamepadUp = 11,
    GamepadAxis = 12,
    Touch = 13,
    TextInput = 14,
    Screenshot = 15,
    StartVideo = 16,
    StopVideo = 17,
    Exit = 18,
}

/// <summary>
/// Unmanaged timed action inside a parsed JSON agent playtest script.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct AgentScriptAction
{
    public AgentScriptActionKind Kind;
    public byte Slot;
    public byte VideoMode;
    public byte HasPosition;
    public int StartFrame;
    public int DurationFrames;
    public int KeyOrButton;
    public int AxisOrFinger;
    public long TouchDeviceId;
    public float X;
    public float Y;
    public float ToX;
    public float ToY;
    public float Value;
    public float Seconds;
    public uint Width;
    public uint Height;
    public int Fps;
    public FixedString256 PathOrText;
}

/// <summary>
/// Native-memory parsed JSON agent playtest script (0 GC during execution, 0 native leaks on Dispose).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct AgentScript
{
    public FixedString64 Name;
    public FixedString256 OutputDir;
    public ulong Seed;
    public int FixedFps;
    public uint Width;
    public uint Height;
    public int ExitAfterFrames;
    public byte Offscreen;
    public byte HasOffscreen;
    public byte Initialized;
    public NativeList<AgentScriptAction> Actions;

    public readonly int ActionCount => Actions.Count;
    public readonly bool IsValid => Initialized != 0 && Actions.IsValid;

    public void Dispose()
    {
        if (Initialized == 0)
        {
            return;
        }

        Actions.Dispose();
        Initialized = 0;
    }
}

/// <summary>
/// Unmanaged drop-in session state orchestrating scripted agent inputs, input recording/replay,
/// scheduled screenshots, and video clip capture across either single-threaded or 2-thread pipelined game loops.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct AgentTestSession
{
    public CaptureSystemState* Capture;
    public LogState* Log;
    public AgentCaptureConfig Config;
    public AgentScript Script;
    public InputRecorder Recorder;
    public InputReplayer Replayer;

    public CaptureRequestHandle CliScreenshotHandle;
    public VideoRecorderHandle ActiveVideoHandle;

    public ulong InputFrameIndex;
    public ulong RenderFrameIndex;
    public float FixedDeltaTime;

    public int ScreenshotsRequested;
    public int ScreenshotsCompleted;
    public int ScreenshotsFailed;
    public int VideosCompleted;
    public int VideosFailed;

    public FixedString256 LastVideoOutputPath;
    public FixedString256 LastContactSheetPath;
    public FixedString256 LastManifestPath;

    public byte Active;
    public byte HasScript;
    public byte IsRecordingInput;
    public byte IsReplayingInput;
    public byte CliVideoStarted;
    public byte CliVideoCompleted;
    public byte CliScreenshotCompleted;
    public byte ShouldExit;
    public byte DeterministicMode;
    public byte OffscreenMode;
    public uint EffectiveWidth;
    public uint EffectiveHeight;
    public ulong EffectiveSeed;
    public int EffectiveExitAfterFrames;
}

/// <summary>
/// Zero-OOP scripted AI-agent test driver, CLI/<c>BRING_CAPTURE_*</c> config parser, and drop-in game session helper.
/// Operates directly on <c>ref InputState</c> without modifying <c>InputState.cs</c>.
/// </summary>
public static unsafe class AgentCaptureSystem
{
    // =========================================================================
    // CLI FLAGS + BRING_CAPTURE_* ENVIRONMENT PARSER
    // =========================================================================

    /// <summary>
    /// Parses standard Bring Engine agent capture CLI flags and <c>BRING_CAPTURE_*</c> environment variables.
    /// CLI flags take precedence over environment variables.
    /// </summary>
    public static bool ParseArgsAndEnv(string[] args, out AgentCaptureConfig config, out string error)
    {
        config = AgentCaptureConfig.Default;
        error = string.Empty;

        // 1. Seed defaults from BRING_CAPTURE_* environment variables first
        ApplyEnvVarPath(AgentCaptureEnvVars.Script, ref config.ScriptPath);
        ApplyEnvVarPath(AgentCaptureEnvVars.Screenshot, ref config.ScreenshotPath);
        if (TryReadEnvInt(AgentCaptureEnvVars.ScreenshotFrame, out int envShotFrame) && envShotFrame >= 0)
        {
            config.ScreenshotFrame = envShotFrame;
            config.HasExplicitScreenshotFrame = 1;
        }

        ApplyEnvVarPath(AgentCaptureEnvVars.Video, ref config.VideoPath);
        if (TryReadEnvFloat(AgentCaptureEnvVars.Seconds, out float envSec) && envSec > 0f)
        {
            config.RecordSeconds = envSec;
            config.HasExplicitRecordSeconds = 1;
        }

        if (TryReadEnvInt(AgentCaptureEnvVars.Fps, out int envFps) && envFps > 0)
        {
            config.RecordFps = Math.Clamp(envFps, 1, 120);
        }

        if (TryReadEnvUInt(AgentCaptureEnvVars.Width, out uint envW))
        {
            config.CaptureWidth = Math.Clamp(envW, 0u, 8192u);
        }

        if (TryReadEnvUInt(AgentCaptureEnvVars.Height, out uint envH))
        {
            config.CaptureHeight = Math.Clamp(envH, 0u, 8192u);
        }

        if (TryReadEnvBool(AgentCaptureEnvVars.Offscreen, out bool envOffscreen))
        {
            config.CaptureOffscreen = (byte)(envOffscreen ? 1 : 0);
            config.HasExplicitOffscreen = 1;
        }

        ApplyEnvVarPath(AgentCaptureEnvVars.OutputDir, ref config.OutputDir);
        ApplyEnvVarPath(AgentCaptureEnvVars.RecordInput, ref config.RecordInputPath);
        ApplyEnvVarPath(AgentCaptureEnvVars.ReplayInput, ref config.ReplayInputPath);

        if (TryReadEnvInt(AgentCaptureEnvVars.ExitAfterFrames, out int envExit) && envExit > 0)
        {
            config.ExitAfterFrames = envExit;
            config.HasExplicitExitAfterFrames = 1;
        }

        if (TryReadEnvBool(AgentCaptureEnvVars.Deterministic, out bool envDet))
        {
            config.DeterministicFixedStep = (byte)(envDet ? 1 : 0);
            config.HasExplicitDeterministic = 1;
        }

        // 2. Apply CLI flags (override environment variables)
        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string raw = args[i];
                if (string.IsNullOrEmpty(raw) || !raw.StartsWith("--", StringComparison.Ordinal))
                {
                    continue;
                }

                string flag = raw;
                string? inlineVal = null;
                int eqIdx = raw.IndexOf('=');
                if (eqIdx > 0)
                {
                    flag = raw.Substring(0, eqIdx);
                    inlineVal = raw.Substring(eqIdx + 1);
                }

                switch (flag)
                {
                    case "--agent-test":
                        if (!TryTakeArgValue(args, ref i, inlineVal, out string scriptPath))
                        {
                            error = "--agent-test requires a script JSON path.";
                            return false;
                        }

                        config.ScriptPath = FixedString256.From(scriptPath.AsSpan());
                        break;

                    case "--screenshot":
                        if (!TryTakeArgValue(args, ref i, inlineVal, out string shotPath))
                        {
                            error = "--screenshot requires an output PNG path.";
                            return false;
                        }

                        config.ScreenshotPath = FixedString256.From(shotPath.AsSpan());
                        break;

                    case "--screenshot-frame":
                        if (!TryTakeArgValue(args, ref i, inlineVal, out string sfStr) ||
                            !int.TryParse(sfStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sf) ||
                            sf < 0)
                        {
                            error = "--screenshot-frame requires a non-negative integer.";
                            return false;
                        }

                        config.ScreenshotFrame = sf;
                        config.HasExplicitScreenshotFrame = 1;
                        break;

                    case "--record-video":
                        if (!TryTakeArgValue(args, ref i, inlineVal, out string vidPath))
                        {
                            error = "--record-video requires an output path.";
                            return false;
                        }

                        config.VideoPath = FixedString256.From(vidPath.AsSpan());
                        break;

                    case "--record-seconds":
                        if (!TryTakeArgValue(args, ref i, inlineVal, out string secStr) ||
                            !float.TryParse(secStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float sec) ||
                            !float.IsFinite(sec) || sec <= 0f)
                        {
                            error = "--record-seconds requires a positive number.";
                            return false;
                        }

                        config.RecordSeconds = sec;
                        config.HasExplicitRecordSeconds = 1;
                        break;

                    case "--record-fps":
                        if (!TryTakeArgValue(args, ref i, inlineVal, out string fpsStr) ||
                            !int.TryParse(fpsStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps) ||
                            fps <= 0)
                        {
                            error = "--record-fps requires a positive integer.";
                            return false;
                        }

                        config.RecordFps = Math.Clamp(fps, 1, 120);
                        break;

                    case "--capture-width":
                        if (!TryTakeArgValue(args, ref i, inlineVal, out string wStr) ||
                            !uint.TryParse(wStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint cw))
                        {
                            error = "--capture-width requires a non-negative integer (0 = framebuffer width).";
                            return false;
                        }

                        config.CaptureWidth = Math.Clamp(cw, 0u, 8192u);
                        break;

                    case "--capture-height":
                        if (!TryTakeArgValue(args, ref i, inlineVal, out string hStr) ||
                            !uint.TryParse(hStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint ch))
                        {
                            error = "--capture-height requires a non-negative integer (0 = framebuffer height).";
                            return false;
                        }

                        config.CaptureHeight = Math.Clamp(ch, 0u, 8192u);
                        break;

                    case "--capture-offscreen":
                        if (inlineVal != null)
                        {
                            config.CaptureOffscreen = (byte)(ParseBoolString(inlineVal) ? 1 : 0);
                        }
                        else
                        {
                            config.CaptureOffscreen = 1;
                        }

                        config.HasExplicitOffscreen = 1;
                        break;

                    case "--capture-out":
                        if (!TryTakeArgValue(args, ref i, inlineVal, out string outDir))
                        {
                            error = "--capture-out requires a directory path.";
                            return false;
                        }

                        config.OutputDir = FixedString256.From(outDir.AsSpan());
                        break;

                    case "--record-input":
                        if (!TryTakeArgValue(args, ref i, inlineVal, out string recIn))
                        {
                            error = "--record-input requires an output .brec path.";
                            return false;
                        }

                        config.RecordInputPath = FixedString256.From(recIn.AsSpan());
                        break;

                    case "--replay-input":
                        if (!TryTakeArgValue(args, ref i, inlineVal, out string repIn))
                        {
                            error = "--replay-input requires an input .brec path.";
                            return false;
                        }

                        config.ReplayInputPath = FixedString256.From(repIn.AsSpan());
                        break;

                    case "--exit-after-frames":
                        if (!TryTakeArgValue(args, ref i, inlineVal, out string exStr) ||
                            !int.TryParse(exStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int exFrames) ||
                            exFrames <= 0)
                        {
                            error = "--exit-after-frames requires a positive integer.";
                            return false;
                        }

                        config.ExitAfterFrames = exFrames;
                        config.HasExplicitExitAfterFrames = 1;
                        break;

                    case "--deterministic-capture":
                        if (inlineVal != null)
                        {
                            config.DeterministicFixedStep = (byte)(ParseBoolString(inlineVal) ? 1 : 0);
                        }
                        else
                        {
                            config.DeterministicFixedStep = 1;
                        }

                        config.HasExplicitDeterministic = 1;
                        break;
                }
            }
        }

        if (config.HasExplicitDeterministic == 0 && config.ShouldUseDeterministicFixedStep)
        {
            config.DeterministicFixedStep = 1;
        }

        return true;
    }

    // =========================================================================
    // ZERO-REFLECTION JSON AGENT SCRIPT LOADER
    // =========================================================================

    public static bool TryLoadScriptFromFile(string filePath, out AgentScript script, out string error)
    {
        script = default;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            error = $"Agent test script not found: '{filePath}'.";
            return false;
        }

        try
        {
            byte[] utf8 = File.ReadAllBytes(filePath);
            return TryLoadScriptFromJson(utf8, out script, out error);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Parses a JSON agent playtest script using zero-reflection <see cref="Utf8JsonReader"/>.
    /// Caller MUST dispose <paramref name="script"/> via <see cref="DisposeScript"/> (0 leaks on error).
    /// </summary>
    public static bool TryLoadScriptFromJson(ReadOnlySpan<byte> utf8Json, out AgentScript script, out string error)
    {
        script = default;
        error = string.Empty;

        if (utf8Json.IsEmpty)
        {
            error = "Agent test script JSON is empty.";
            return false;
        }

        var parsed = new AgentScript
        {
            Name = FixedString64.From("agent_test"),
            FixedFps = 60,
            Width = 0u,
            Height = 0u,
            ExitAfterFrames = 0,
            Actions = NativeList<AgentScriptAction>.CreateGrowable(32),
            Initialized = 1,
        };

        try
        {
            var readerOptions = new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            };

            // Pre-scan top-level fixed_fps so "fixed_fps" works regardless of JSON property ordering relative to "actions"
            var preScan = new Utf8JsonReader(utf8Json, readerOptions);
            if (!preScan.Read() || preScan.TokenType != JsonTokenType.StartObject)
            {
                parsed.Dispose();
                error = "Agent test script root must be a JSON object.";
                return false;
            }

            while (preScan.Read())
            {
                if (preScan.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (preScan.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                bool isFixedFps = preScan.ValueTextEquals("fixed_fps"u8);
                if (!preScan.Read())
                {
                    break;
                }

                if (isFixedFps && preScan.TokenType == JsonTokenType.Number && preScan.TryGetInt32(out int preFps) && preFps > 0)
                {
                    parsed.FixedFps = Math.Clamp(preFps, 1, 240);
                }
                else
                {
                    preScan.Skip();
                }
            }

            var reader = new Utf8JsonReader(utf8Json, readerOptions);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                parsed.Dispose();
                error = "Agent test script root must be a JSON object.";
                return false;
            }

            int cursorFrame = 0;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                string prop = reader.GetString() ?? string.Empty;
                if (!reader.Read())
                {
                    break;
                }

                switch (prop)
                {
                    case "name":
                        if (reader.TokenType == JsonTokenType.String)
                        {
                            parsed.Name = FixedString64.From((reader.GetString() ?? string.Empty).AsSpan());
                        }
                        else
                        {
                            reader.Skip();
                        }

                        break;

                    case "output_dir":
                        if (reader.TokenType == JsonTokenType.String)
                        {
                            parsed.OutputDir = FixedString256.From((reader.GetString() ?? string.Empty).AsSpan());
                        }
                        else
                        {
                            reader.Skip();
                        }

                        break;

                    case "seed":
                        if (reader.TokenType == JsonTokenType.Number && reader.TryGetUInt64(out ulong seed))
                        {
                            parsed.Seed = seed;
                        }
                        else
                        {
                            reader.Skip();
                        }

                        break;

                    case "fixed_fps":
                        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int ffps) && ffps > 0)
                        {
                            parsed.FixedFps = Math.Clamp(ffps, 1, 240);
                        }
                        else
                        {
                            reader.Skip();
                        }

                        break;

                    case "width":
                        if (reader.TokenType == JsonTokenType.Number && reader.TryGetUInt32(out uint w))
                        {
                            parsed.Width = Math.Clamp(w, 0u, 8192u);
                        }
                        else
                        {
                            reader.Skip();
                        }

                        break;

                    case "height":
                        if (reader.TokenType == JsonTokenType.Number && reader.TryGetUInt32(out uint h))
                        {
                            parsed.Height = Math.Clamp(h, 0u, 8192u);
                        }
                        else
                        {
                            reader.Skip();
                        }

                        break;

                    case "exit_after_frames":
                        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int ef) && ef > 0)
                        {
                            parsed.ExitAfterFrames = ef;
                        }
                        else
                        {
                            reader.Skip();
                        }

                        break;

                    case "offscreen":
                        if (reader.TokenType == JsonTokenType.True || reader.TokenType == JsonTokenType.False)
                        {
                            parsed.Offscreen = (byte)(reader.GetBoolean() ? 1 : 0);
                            parsed.HasOffscreen = 1;
                        }
                        else
                        {
                            reader.Skip();
                        }

                        break;

                    case "actions":
                        if (reader.TokenType != JsonTokenType.StartArray)
                        {
                            parsed.Dispose();
                            error = "'actions' must be a JSON array.";
                            return false;
                        }

                        while (reader.Read())
                        {
                            if (reader.TokenType == JsonTokenType.EndArray)
                            {
                                break;
                            }

                            if (reader.TokenType != JsonTokenType.StartObject)
                            {
                                reader.Skip();
                                continue;
                            }

                            if (!ParseActionObject(ref reader, parsed.FixedFps, ref cursorFrame, out AgentScriptAction action, out string actErr))
                            {
                                parsed.Dispose();
                                error = actErr;
                                return false;
                            }

                            if (action.Kind != AgentScriptActionKind.Wait)
                            {
                                parsed.Actions.Add(in action);
                            }
                        }

                        break;

                    default:
                        reader.Skip();
                        break;
                }
            }

            script = parsed;
            return true;
        }
        catch (Exception ex)
        {
            parsed.Dispose();
            error = $"Failed to parse agent test script JSON: {ex.Message}";
            return false;
        }
    }

    public static void DisposeScript(ref AgentScript script) => script.Dispose();

    // =========================================================================
    // DROP-IN SESSION LIFECYCLE
    // =========================================================================

    /// <summary>
    /// Initializes an <see cref="AgentTestSession"/> from parsed CLI/env config, loading any JSON script
    /// or <c>.brec</c> input replay file and scheduling initial CLI screenshot/video operations.
    /// </summary>
    public static bool StartSession(
        AgentTestSession* session,
        CaptureSystemState* capture,
        in AgentCaptureConfig config,
        LogState* log,
        out string error)
    {
        error = string.Empty;
        if (session == null)
        {
            error = "AgentTestSession pointer is null.";
            return false;
        }

        *session = default;
        session->Capture = capture;
        session->Log = log;
        session->Config = config;
        session->FixedDeltaTime = 1f / Math.Max(1, config.FixedFps);
        session->EffectiveWidth = config.CaptureWidth;
        session->EffectiveHeight = config.CaptureHeight;
        session->EffectiveSeed = config.Seed;
        session->EffectiveExitAfterFrames = config.ExitAfterFrames;
        session->OffscreenMode = config.CaptureOffscreen;
        session->DeterministicMode = (byte)(config.ShouldUseDeterministicFixedStep ? 1 : 0);

        // 1. Load optional JSON script
        if (config.ScriptPath.Length > 0)
        {
            string scriptPath = config.ScriptPath.ToString();
            if (!TryLoadScriptFromFile(scriptPath, out AgentScript script, out error))
            {
                if (log != null && Volatile.Read(ref log->Active) != 0)
                {
                    LogSystem.Error(log, $"AgentTestSession failed loading script '{scriptPath}': {error}");
                }

                return false;
            }

            session->Script = script;
            session->HasScript = 1;
            if (config.HasExplicitDeterministic == 0)
            {
                session->DeterministicMode = 1;
            }

            session->FixedDeltaTime = 1f / Math.Max(1, script.FixedFps);

            if (session->EffectiveWidth == 0u && script.Width > 0u)
            {
                session->EffectiveWidth = script.Width;
            }

            if (session->EffectiveHeight == 0u && script.Height > 0u)
            {
                session->EffectiveHeight = script.Height;
            }

            if (session->EffectiveSeed == 0UL && script.Seed != 0UL)
            {
                session->EffectiveSeed = script.Seed;
            }

            if (config.HasExplicitExitAfterFrames == 0 && script.ExitAfterFrames > 0)
            {
                session->EffectiveExitAfterFrames = script.ExitAfterFrames;
            }

            if (config.HasExplicitOffscreen == 0 && script.HasOffscreen != 0)
            {
                session->OffscreenMode = script.Offscreen;
            }
        }

        // 2. Load optional input replay file
        if (config.ReplayInputPath.Length > 0)
        {
            string replayPath = config.ReplayInputPath.ToString();
            if (!InputReplaySystem.LoadFromFile(replayPath, out InputReplayer replayer, out error))
            {
                CleanupSessionOnInitFailure(session);
                if (log != null && Volatile.Read(ref log->Active) != 0)
                {
                    LogSystem.Error(log, $"AgentTestSession failed loading replay '{replayPath}': {error}");
                }

                return false;
            }

            session->Replayer = replayer;
            session->IsReplayingInput = 1;
            if (config.HasExplicitDeterministic == 0)
            {
                session->DeterministicMode = 1;
            }

            if (session->EffectiveSeed == 0UL && replayer.Seed != 0UL)
            {
                session->EffectiveSeed = replayer.Seed;
            }

            if (replayer.FixedTickHz > 0u)
            {
                session->FixedDeltaTime = 1f / replayer.FixedTickHz;
            }
        }

        // 3. Start optional input recorder
        if (config.RecordInputPath.Length > 0)
        {
            uint hz = (uint)Math.Max(1, (int)MathF.Round(1f / session->FixedDeltaTime));
            session->Recorder = InputRecorder.Create(1024, hz, session->EffectiveSeed);
            session->IsRecordingInput = 1;
        }

        // 4. Schedule optional CLI one-shot screenshot
        if (config.ScreenshotPath.Length > 0 && capture != null && Volatile.Read(ref capture->Active) != 0)
        {
            string resolvedShot = ResolveSessionOutputPath(session, config.ScreenshotPath.ToString());
            ulong targetFrame = (ulong)Math.Max(0, config.ScreenshotFrame);
            session->CliScreenshotHandle = CaptureSystem.ScheduleScreenshot(
                capture,
                targetFrame,
                resolvedShot.AsSpan(),
                session->EffectiveWidth,
                session->EffectiveHeight);

            if (session->CliScreenshotHandle.IsValid)
            {
                session->ScreenshotsRequested++;
            }
        }

        session->Active = 1;

        if (log != null && Volatile.Read(ref log->Active) != 0 && config.IsAnyCaptureFeatureActive)
        {
            LogSystem.Info(
                log,
                $"AgentTestSession started (script={session->HasScript}, replay={session->IsReplayingInput}, recordInput={session->IsRecordingInput}, offscreen={session->OffscreenMode}, exitAfter={session->EffectiveExitAfterFrames})");
        }

        return true;
    }

    /// <summary>
    /// Applies scripted JSON actions or replayed <c>.brec</c> inputs onto <paramref name="input"/> and records
    /// <paramref name="input"/> if <c>--record-input</c> is active. 0 GC allocations on hot paths.
    /// Call on the Main Thread right after <c>PlatformSystem.PollEvents</c>.
    /// </summary>
    public static void ApplyInputForFrame(AgentTestSession* session, ref InputState input, bool inputAlreadyBegun = false)
    {
        if (session == null || session->Active == 0)
        {
            return;
        }

        int frame = (int)session->InputFrameIndex;

        if (session->IsReplayingInput != 0)
        {
            bool stepped = InputReplaySystem.StepReplay(ref session->Replayer, ref input, inputAlreadyBegun);
            if (!stepped)
            {
                // Advance frame edges & release any held inputs cleanly once replay reaches EOF so last-frame edges never repeat
                if (!inputAlreadyBegun)
                {
                    input.BeginFrame();
                }

                ClearHeldInputsAfterReplayEof(ref input);
                if (session->EffectiveExitAfterFrames == 0 && session->HasScript == 0 && !session->ActiveVideoHandle.IsValid)
                {
                    session->ShouldExit = 1;
                }
            }
        }
        else if (session->HasScript != 0 && session->Script.IsValid)
        {
            // Scripted test mode takes deterministic ownership of input edges for this frame
            if (!inputAlreadyBegun)
            {
                input.BeginFrame();
            }

            ApplyScriptInputsForFrame(ref session->Script, frame, ref input);
        }

        if (session->IsRecordingInput != 0)
        {
            InputReplaySystem.RecordFrame(ref session->Recorder, in input);
        }

        session->InputFrameIndex++;
    }

    /// <summary>
    /// Executes scheduled screenshots, script capture actions (<c>screenshot</c>/<c>start_video</c>/<c>stop_video</c>/<c>exit</c>),
    /// active video frame capture, and zero-GC completion polling after a GPU frame renders.
    /// Pass <paramref name="frameWasRendered"/> = <c>false</c> on the initial priming step of 2-thread <c>EnginePipelineSystem</c>
    /// when no render packet was submitted yet so render frame N aligns 1:1 with logic frame N.
    /// </summary>
    public static void PostRenderFrame(
        AgentTestSession* session,
        ref GpuContext gpu,
        float deltaTime,
        bool frameWasRendered = true)
    {
        if (session == null || session->Active == 0)
        {
            return;
        }

        PollCaptureResults(session);

        if (!frameWasRendered)
        {
            return;
        }

        ulong renderFrame = session->RenderFrameIndex;

        // 1. Start CLI --record-video automatically on first rendered frame
        if (session->Config.VideoPath.Length > 0 && session->CliVideoStarted == 0 && session->Capture != null)
        {
            session->CliVideoStarted = 1;
            string resolvedVideo = ResolveSessionOutputPath(session, session->Config.VideoPath.ToString());
            VideoRecordOptions vopt = VideoRecordOptions.CreateDefault(
                resolvedVideo.AsSpan(),
                session->Config.RecordFps,
                session->Config.RecordSeconds,
                session->EffectiveWidth,
                session->EffectiveHeight);
            vopt.TimingMode = session->DeterministicMode != 0
                ? VideoTimingMode.DeterministicFixedStep
                : VideoTimingMode.RealTime;
            session->ActiveVideoHandle = CaptureSystem.StartVideoRecording(session->Capture, in vopt);
            if (!session->ActiveVideoHandle.IsValid)
            {
                session->VideosFailed++;
                session->CliVideoCompleted = 1;
            }
        }

        // 2. Process script capture actions aligned to this exact render frame
        if (session->HasScript != 0 && session->Script.IsValid)
        {
            ProcessScriptCaptureActionsGpu(session, ref gpu, (int)renderFrame);
        }

        // 3. Process scheduled CLI screenshots
        if (session->Capture != null)
        {
            CaptureSystem.ProcessScheduledScreenshots(session->Capture, ref gpu, renderFrame);
        }

        // 4. Capture active video frame
        if (session->Capture != null && session->ActiveVideoHandle.IsValid)
        {
            float sampleDt = session->DeterministicMode != 0 ? session->FixedDeltaTime : deltaTime;
            CaptureSystem.CaptureVideoFrame(session->Capture, session->ActiveVideoHandle, ref gpu, sampleDt);
        }

        // 5. Poll completions & check exit triggers
        PollCaptureResults(session);
        session->RenderFrameIndex = renderFrame + 1UL;
        EvaluateAutoExit(session);
    }

    /// <summary>
    /// Headless RGBA8 equivalent of <see cref="PostRenderFrame"/> for CI tests without an SDL3 GPU device.
    /// Drives script screenshots, video/contact-sheet capture, and auto-exit deterministically.
    /// </summary>
    public static void PostRenderFrameHeadlessRgba(
        AgentTestSession* session,
        byte* rgbaPtr,
        uint width,
        uint height,
        float deltaTime)
    {
        if (session == null || session->Active == 0)
        {
            return;
        }

        PollCaptureResults(session);
        ulong renderFrame = session->RenderFrameIndex;

        if (session->Config.VideoPath.Length > 0 && session->CliVideoStarted == 0 && session->Capture != null)
        {
            session->CliVideoStarted = 1;
            string resolvedVideo = ResolveSessionOutputPath(session, session->Config.VideoPath.ToString());
            uint vidW = session->EffectiveWidth > 0u ? session->EffectiveWidth : width;
            uint vidH = session->EffectiveHeight > 0u ? session->EffectiveHeight : height;
            VideoRecordOptions vopt = VideoRecordOptions.CreateDefault(
                resolvedVideo.AsSpan(),
                session->Config.RecordFps,
                session->Config.RecordSeconds,
                vidW,
                vidH);
            vopt.TimingMode = session->DeterministicMode != 0
                ? VideoTimingMode.DeterministicFixedStep
                : VideoTimingMode.RealTime;
            session->ActiveVideoHandle = CaptureSystem.StartVideoRecording(session->Capture, in vopt);
            if (!session->ActiveVideoHandle.IsValid)
            {
                session->VideosFailed++;
                session->CliVideoCompleted = 1;
            }
        }

        if (session->HasScript != 0 && session->Script.IsValid)
        {
            ProcessScriptCaptureActionsHeadless(session, rgbaPtr, width, height, (int)renderFrame);
        }

        if (session->Capture != null && rgbaPtr != null && width > 0u && height > 0u)
        {
            CaptureSystem.ProcessScheduledScreenshotsRgba(session->Capture, rgbaPtr, width, height, renderFrame);
        }

        if (session->Capture != null && session->ActiveVideoHandle.IsValid && rgbaPtr != null && width > 0u && height > 0u)
        {
            float sampleDt = session->DeterministicMode != 0 ? session->FixedDeltaTime : deltaTime;
            CaptureSystem.CaptureVideoFrameRgba(session->Capture, session->ActiveVideoHandle, rgbaPtr, width, height, sampleDt);
        }

        PollCaptureResults(session);
        session->RenderFrameIndex = renderFrame + 1UL;
        EvaluateAutoExit(session);
    }

    /// <summary>
    /// Finalizes any active video recording, waits for all queued screenshots/videos to flush to disk,
    /// writes any recorded <c>.brec</c> input file, and disposes all native session memory (0 leaks).
    /// Call BEFORE <see cref="CaptureSystem.Stop"/>, <see cref="GpuSystem.Dispose(ref GpuContext, ref BringEngine.Assets.AssetRegistry)"/>,
    /// and <see cref="LogSystem.Stop"/>.
    /// </summary>
    public static void StopSession(AgentTestSession* session)
    {
        if (session == null || session->Active == 0)
        {
            return;
        }

        if (session->Capture != null && Volatile.Read(ref session->Capture->Active) != 0)
        {
            if (session->ActiveVideoHandle.IsValid)
            {
                CaptureSystem.StopVideoRecording(session->Capture, session->ActiveVideoHandle);
            }

            CaptureSystem.WaitForIdle(session->Capture, 30000);
            PollCaptureResults(session);
        }

        if (session->IsRecordingInput != 0 && session->Config.RecordInputPath.Length > 0)
        {
            string outPath = ResolveSessionOutputPath(session, session->Config.RecordInputPath.ToString());
            bool saved = InputReplaySystem.SaveToFile(in session->Recorder, outPath);
            if (session->Log != null && Volatile.Read(ref session->Log->Active) != 0)
            {
                if (saved)
                {
                    LogSystem.Info(session->Log, $"Input recording saved: {outPath} ({session->Recorder.FrameCount} frames)");
                }
                else
                {
                    LogSystem.Error(session->Log, $"Failed saving input recording: {outPath}");
                }
            }
        }

        if (session->Log != null && Volatile.Read(ref session->Log->Active) != 0 && session->Config.IsAnyCaptureFeatureActive)
        {
            LogSystem.Info(
                session->Log,
                $"AgentTestSession finished: frames={session->RenderFrameIndex}, screenshots={session->ScreenshotsCompleted}/{session->ScreenshotsRequested}, videos={session->VideosCompleted}");
        }

        if (session->HasScript != 0)
        {
            session->Script.Dispose();
            session->HasScript = 0;
        }

        if (session->IsRecordingInput != 0)
        {
            session->Recorder.Dispose();
            session->IsRecordingInput = 0;
        }

        if (session->IsReplayingInput != 0)
        {
            session->Replayer.Dispose();
            session->IsReplayingInput = 0;
        }

        session->ActiveVideoHandle = VideoRecorderHandle.Invalid;
        session->Active = 0;
    }

    // =========================================================================
    // KEY / GAMEPAD NAME PARSERS (PUBLIC HELPERS)
    // =========================================================================

    public static bool TryParseKeyCode(ReadOnlySpan<char> name, out KeyCode key)
    {
        key = KeyCode.Unknown;
        ReadOnlySpan<char> s = name.Trim();
        if (s.IsEmpty)
        {
            return false;
        }

        // Handle single-character alphanumeric key names ('A'..'Z', '0'..'9') BEFORE numeric scancode parsing
        if (s.Length == 1)
        {
            char c = char.ToUpperInvariant(s[0]);
            if (c >= 'A' && c <= 'Z')
            {
                key = (KeyCode)((int)KeyCode.A + (c - 'A'));
                return true;
            }

            if (c >= '1' && c <= '9')
            {
                key = (KeyCode)((int)KeyCode.Num1 + (c - '1'));
                return true;
            }

            if (c == '0')
            {
                key = KeyCode.Num0;
                return true;
            }

            return false;
        }

        if (s.Equals("Enter", StringComparison.OrdinalIgnoreCase))
        {
            key = KeyCode.Return;
            return true;
        }

        if (s.Equals("Esc", StringComparison.OrdinalIgnoreCase))
        {
            key = KeyCode.Escape;
            return true;
        }

        if (s.Equals("Ctrl", StringComparison.OrdinalIgnoreCase))
        {
            key = KeyCode.LeftCtrl;
            return true;
        }

        if (s.Equals("Shift", StringComparison.OrdinalIgnoreCase))
        {
            key = KeyCode.LeftShift;
            return true;
        }

        if (s.Equals("Alt", StringComparison.OrdinalIgnoreCase))
        {
            key = KeyCode.LeftAlt;
            return true;
        }

        if (IsAsciiDigitsOnly(s))
        {
            if (int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int num) && num > 0 && num < 512)
            {
                key = (KeyCode)num;
                return true;
            }

            return false;
        }

        if (!IsAsciiLetter(s[0]))
        {
            return false;
        }

        return Enum.TryParse(s, ignoreCase: true, out key) && key != KeyCode.Unknown && Enum.IsDefined(key);
    }

    public static bool TryParseGamepadButton(ReadOnlySpan<char> name, out GamepadButton button)
    {
        button = GamepadButton.South;
        ReadOnlySpan<char> s = name.Trim();
        if (s.IsEmpty)
        {
            return false;
        }

        if (s.Equals("A", StringComparison.OrdinalIgnoreCase) || s.Equals("Cross", StringComparison.OrdinalIgnoreCase))
        {
            button = GamepadButton.South;
            return true;
        }

        if (s.Equals("B", StringComparison.OrdinalIgnoreCase) || s.Equals("Circle", StringComparison.OrdinalIgnoreCase))
        {
            button = GamepadButton.East;
            return true;
        }

        if (s.Equals("X", StringComparison.OrdinalIgnoreCase) || s.Equals("Square", StringComparison.OrdinalIgnoreCase))
        {
            button = GamepadButton.West;
            return true;
        }

        if (s.Equals("Y", StringComparison.OrdinalIgnoreCase) || s.Equals("Triangle", StringComparison.OrdinalIgnoreCase))
        {
            button = GamepadButton.North;
            return true;
        }

        if (s.Equals("LB", StringComparison.OrdinalIgnoreCase) || s.Equals("L1", StringComparison.OrdinalIgnoreCase))
        {
            button = GamepadButton.LeftShoulder;
            return true;
        }

        if (s.Equals("RB", StringComparison.OrdinalIgnoreCase) || s.Equals("R1", StringComparison.OrdinalIgnoreCase))
        {
            button = GamepadButton.RightShoulder;
            return true;
        }

        if (!IsAsciiLetter(s[0]))
        {
            return false;
        }

        return Enum.TryParse(s, ignoreCase: true, out button) && button < GamepadButton.Count && Enum.IsDefined(button);
    }

    public static bool TryParseGamepadAxis(ReadOnlySpan<char> name, out GamepadAxis axis)
    {
        axis = GamepadAxis.LeftX;
        ReadOnlySpan<char> s = name.Trim();
        if (s.IsEmpty)
        {
            return false;
        }

        if (s.Equals("LT", StringComparison.OrdinalIgnoreCase) || s.Equals("L2", StringComparison.OrdinalIgnoreCase))
        {
            axis = GamepadAxis.LeftTrigger;
            return true;
        }

        if (s.Equals("RT", StringComparison.OrdinalIgnoreCase) || s.Equals("R2", StringComparison.OrdinalIgnoreCase))
        {
            axis = GamepadAxis.RightTrigger;
            return true;
        }

        if (!IsAsciiLetter(s[0]))
        {
            return false;
        }

        return Enum.TryParse(s, ignoreCase: true, out axis) && axis < GamepadAxis.Count && Enum.IsDefined(axis);
    }

    private static bool IsAsciiLetter(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    private static bool IsAsciiDigitsOnly(ReadOnlySpan<char> s)
    {
        if (s.IsEmpty)
        {
            return false;
        }

        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] < '0' || s[i] > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static void ClearHeldInputsAfterReplayEof(ref InputState input)
    {
        for (int w = 0; w < 8; w++)
        {
            input.KeysDown[w] = 0UL;
        }

        input.MouseButtonsDown = 0u;
        input.ClearTextInput();
        ClearGamepadHeld(ref input.Gamepad0);
        ClearGamepadHeld(ref input.Gamepad1);
        ClearGamepadHeld(ref input.Gamepad2);
        ClearGamepadHeld(ref input.Gamepad3);
        if (input.TouchCount > 0)
        {
            input.ClearTouches();
        }
    }

    private static void ClearGamepadHeld(ref GamepadState gp)
    {
        gp.ButtonsDown = 0u;
        gp.LeftX = 0f;
        gp.LeftY = 0f;
        gp.RightX = 0f;
        gp.RightY = 0f;
        gp.LeftTrigger = 0f;
        gp.RightTrigger = 0f;
    }

    // =========================================================================
    // INTERNAL SCRIPT EXECUTION & HELPERS
    // =========================================================================

    private static void ApplyScriptInputsForFrame(ref AgentScript script, int frame, ref InputState input)
    {
        int count = script.Actions.Count;

        // Pass 1: apply release / end transitions first so an ending hold listed later in JSON
        // never clobbers a newly starting or overlapping hold on the exact same frame.
        for (int i = 0; i < count; i++)
        {
            ref readonly AgentScriptAction act = ref script.Actions[i];
            int start = act.StartFrame;
            int dur = Math.Max(1, act.DurationFrames);
            long end64 = (long)start + dur;

            switch (act.Kind)
            {
                case AgentScriptActionKind.KeyUp:
                    if (frame == start)
                    {
                        input.SetKey(act.KeyOrButton, false);
                    }

                    break;

                case AgentScriptActionKind.KeyHold:
                    if (frame == end64)
                    {
                        input.SetKey(act.KeyOrButton, false);
                    }

                    break;

                case AgentScriptActionKind.MouseUp:
                    if (frame == start && (uint)act.KeyOrButton < 32u)
                    {
                        input.MouseButtonsDown &= ~(1u << act.KeyOrButton);
                    }

                    break;

                case AgentScriptActionKind.MouseClick:
                    if (frame == end64 && (uint)act.KeyOrButton < 32u)
                    {
                        input.MouseButtonsDown &= ~(1u << act.KeyOrButton);
                    }

                    break;

                case AgentScriptActionKind.GamepadUp:
                    if (frame == start)
                    {
                        input.SetGamepadButton(act.Slot, (GamepadButton)act.KeyOrButton, false);
                    }

                    break;

                case AgentScriptActionKind.GamepadButton:
                    if (frame == end64)
                    {
                        input.SetGamepadButton(act.Slot, (GamepadButton)act.KeyOrButton, false);
                    }

                    break;

                case AgentScriptActionKind.GamepadAxis:
                    if (frame == end64 && act.DurationFrames > 0)
                    {
                        input.SetGamepadAxis(act.Slot, (GamepadAxis)act.AxisOrFinger, 0f);
                    }

                    break;

                case AgentScriptActionKind.Touch:
                    if (frame == end64)
                    {
                        input.EndTouch(act.TouchDeviceId, act.AxisOrFinger, act.ToX, act.ToY, cancelled: false);
                    }

                    break;
            }
        }

        // Pass 2: apply press / active / continuous transitions
        for (int i = 0; i < count; i++)
        {
            ref readonly AgentScriptAction act = ref script.Actions[i];
            int start = act.StartFrame;
            int dur = Math.Max(1, act.DurationFrames);
            long end64 = (long)start + dur;

            switch (act.Kind)
            {
                case AgentScriptActionKind.KeyDown:
                    if (frame == start)
                    {
                        input.SetKey(act.KeyOrButton, true);
                    }

                    break;

                case AgentScriptActionKind.KeyHold:
                    if (frame >= start && frame < end64)
                    {
                        input.SetKey(act.KeyOrButton, true);
                    }

                    break;

                case AgentScriptActionKind.MouseMove:
                    if (frame >= start && frame < end64)
                    {
                        float t = dur <= 1 ? 1f : (float)(frame - start) / (dur - 1);
                        float nx = act.X + (act.ToX - act.X) * t;
                        float ny = act.Y + (act.ToY - act.Y) * t;
                        input.MouseDeltaX += nx - input.MouseX;
                        input.MouseDeltaY += ny - input.MouseY;
                        input.MouseX = nx;
                        input.MouseY = ny;
                    }

                    break;

                case AgentScriptActionKind.MouseDown:
                    if (frame == start)
                    {
                        if (act.HasPosition != 0)
                        {
                            input.MouseDeltaX += act.X - input.MouseX;
                            input.MouseDeltaY += act.Y - input.MouseY;
                            input.MouseX = act.X;
                            input.MouseY = act.Y;
                        }

                        if ((uint)act.KeyOrButton < 32u)
                        {
                            input.MouseButtonsDown |= 1u << act.KeyOrButton;
                        }
                    }

                    break;

                case AgentScriptActionKind.MouseClick:
                    if (frame >= start && frame < end64)
                    {
                        if (act.HasPosition != 0)
                        {
                            input.MouseDeltaX += act.X - input.MouseX;
                            input.MouseDeltaY += act.Y - input.MouseY;
                            input.MouseX = act.X;
                            input.MouseY = act.Y;
                        }

                        if ((uint)act.KeyOrButton < 32u)
                        {
                            input.MouseButtonsDown |= 1u << act.KeyOrButton;
                        }
                    }

                    break;

                case AgentScriptActionKind.MouseWheel:
                    if (frame == start)
                    {
                        input.MouseWheelY += act.Value;
                    }

                    break;

                case AgentScriptActionKind.GamepadDown:
                    if (frame == start)
                    {
                        input.SetGamepadButton(act.Slot, (GamepadButton)act.KeyOrButton, true);
                    }

                    break;

                case AgentScriptActionKind.GamepadButton:
                    if (frame >= start && frame < end64)
                    {
                        input.SetGamepadButton(act.Slot, (GamepadButton)act.KeyOrButton, true);
                    }

                    break;

                case AgentScriptActionKind.GamepadAxis:
                    if (frame >= start && frame < end64)
                    {
                        input.SetGamepadAxis(act.Slot, (GamepadAxis)act.AxisOrFinger, act.Value);
                    }

                    break;

                case AgentScriptActionKind.Touch:
                    if (frame >= start && frame < end64)
                    {
                        float t = dur <= 1 ? 0f : (float)(frame - start) / (dur - 1);
                        float tx = act.X + (act.ToX - act.X) * t;
                        float ty = act.Y + (act.ToY - act.Y) * t;
                        input.UpsertTouch(act.TouchDeviceId, act.AxisOrFinger, tx, ty, act.Value, TouchSource.Synthetic);
                    }

                    break;

                case AgentScriptActionKind.TextInput:
                    if (frame == start && act.PathOrText.Length > 0)
                    {
                        input.AppendTextInputUtf8(act.PathOrText.AsUtf8Span());
                    }

                    break;
            }
        }
    }

    private static void ProcessScriptCaptureActionsGpu(AgentTestSession* session, ref GpuContext gpu, int renderFrame)
    {
        int count = session->Script.Actions.Count;
        for (int i = 0; i < count; i++)
        {
            ref readonly AgentScriptAction act = ref session->Script.Actions[i];
            if (act.StartFrame != renderFrame)
            {
                continue;
            }

            switch (act.Kind)
            {
                case AgentScriptActionKind.Screenshot:
                    if (session->Capture != null && act.PathOrText.Length > 0)
                    {
                        string path = ResolveSessionOutputPath(session, act.PathOrText.ToString());
                        uint reqW = act.Width > 0u ? act.Width : session->EffectiveWidth;
                        uint reqH = act.Height > 0u ? act.Height : session->EffectiveHeight;
                        CaptureRequestHandle h = CaptureSystem.CaptureScreenshotAsync(session->Capture, ref gpu, path.AsSpan(), reqW, reqH);
                        if (h.IsValid)
                        {
                            session->ScreenshotsRequested++;
                        }
                    }

                    break;

                case AgentScriptActionKind.StartVideo:
                    StartScriptVideo(session, in act);
                    break;

                case AgentScriptActionKind.StopVideo:
                    if (session->Capture != null && session->ActiveVideoHandle.IsValid)
                    {
                        CaptureSystem.StopVideoRecording(session->Capture, session->ActiveVideoHandle);
                    }

                    break;

                case AgentScriptActionKind.Exit:
                    session->ShouldExit = 1;
                    break;
            }
        }
    }

    private static void ProcessScriptCaptureActionsHeadless(AgentTestSession* session, byte* rgbaPtr, uint width, uint height, int renderFrame)
    {
        int count = session->Script.Actions.Count;
        for (int i = 0; i < count; i++)
        {
            ref readonly AgentScriptAction act = ref session->Script.Actions[i];
            if (act.StartFrame != renderFrame)
            {
                continue;
            }

            switch (act.Kind)
            {
                case AgentScriptActionKind.Screenshot:
                    if (session->Capture != null && rgbaPtr != null && width > 0u && height > 0u && act.PathOrText.Length > 0)
                    {
                        string path = ResolveSessionOutputPath(session, act.PathOrText.ToString());
                        uint reqW = act.Width > 0u ? act.Width : session->EffectiveWidth;
                        uint reqH = act.Height > 0u ? act.Height : session->EffectiveHeight;
                        CaptureRequestHandle h = CaptureSystem.CaptureRgbaAsync(session->Capture, rgbaPtr, width, height, path.AsSpan(), reqW, reqH);
                        if (h.IsValid)
                        {
                            session->ScreenshotsRequested++;
                        }
                    }

                    break;

                case AgentScriptActionKind.StartVideo:
                    StartScriptVideo(session, in act);
                    break;

                case AgentScriptActionKind.StopVideo:
                    if (session->Capture != null && session->ActiveVideoHandle.IsValid)
                    {
                        CaptureSystem.StopVideoRecording(session->Capture, session->ActiveVideoHandle);
                    }

                    break;

                case AgentScriptActionKind.Exit:
                    session->ShouldExit = 1;
                    break;
            }
        }
    }

    private static void StartScriptVideo(AgentTestSession* session, in AgentScriptAction act)
    {
        if (session->Capture == null || act.PathOrText.Length <= 0)
        {
            return;
        }

        if (session->ActiveVideoHandle.IsValid)
        {
            CaptureSystem.StopVideoRecording(session->Capture, session->ActiveVideoHandle);
            session->ActiveVideoHandle = VideoRecorderHandle.Invalid;
        }

        string path = ResolveSessionOutputPath(session, act.PathOrText.ToString());
        int fps = act.Fps > 0 ? act.Fps : session->Config.RecordFps;
        uint w = act.Width > 0u ? act.Width : session->EffectiveWidth;
        uint h = act.Height > 0u ? act.Height : session->EffectiveHeight;
        VideoRecordOptions vopt = VideoRecordOptions.CreateDefault(path.AsSpan(), fps, act.Seconds, w, h);
        vopt.Mode = (VideoOutputMode)act.VideoMode;
        vopt.TimingMode = session->DeterministicMode != 0
            ? VideoTimingMode.DeterministicFixedStep
            : VideoTimingMode.RealTime;
        session->ActiveVideoHandle = CaptureSystem.StartVideoRecording(session->Capture, in vopt);
    }

    private static void PollCaptureResults(AgentTestSession* session)
    {
        if (session->Capture == null)
        {
            return;
        }

        while (CaptureSystem.PollCompleted(session->Capture, out CaptureResult res))
        {
            if (res.OpKind == CaptureOpKind.Screenshot)
            {
                if (res.IsSuccess)
                {
                    session->ScreenshotsCompleted++;
                }
                else
                {
                    session->ScreenshotsFailed++;
                }

                if (res.RequestHandle == session->CliScreenshotHandle)
                {
                    session->CliScreenshotCompleted = 1;
                }
            }
            else if (res.OpKind == CaptureOpKind.VideoFinalized)
            {
                if (res.IsSuccess)
                {
                    session->VideosCompleted++;
                }
                else
                {
                    session->VideosFailed++;
                }

                if (res.OutputPath.Length > 0)
                {
                    session->LastVideoOutputPath = res.OutputPath;
                }

                if (res.ContactSheetPath.Length > 0)
                {
                    session->LastContactSheetPath = res.ContactSheetPath;
                }

                if (res.ManifestPath.Length > 0)
                {
                    session->LastManifestPath = res.ManifestPath;
                }

                if (res.RecorderHandle == session->ActiveVideoHandle)
                {
                    session->ActiveVideoHandle = VideoRecorderHandle.Invalid;
                    if (session->CliVideoStarted != 0)
                    {
                        session->CliVideoCompleted = 1;
                    }
                }
            }
        }
    }

    private static void EvaluateAutoExit(AgentTestSession* session)
    {
        if (session->ShouldExit != 0)
        {
            return;
        }

        if (session->EffectiveExitAfterFrames > 0 && session->RenderFrameIndex >= (ulong)session->EffectiveExitAfterFrames)
        {
            session->ShouldExit = 1;
            return;
        }

        // If launched solely with CLI --screenshot / --record-video (no script, no explicit --exit-after-frames),
        // exit cleanly once the requested CLI artifacts finish!
        bool hasExplicitFrameLimit = session->EffectiveExitAfterFrames > 0;
        if (!hasExplicitFrameLimit && session->HasScript == 0 && session->IsReplayingInput == 0 && session->IsRecordingInput == 0)
        {
            bool wantShot = session->Config.ScreenshotPath.Length > 0;
            bool wantVideo = session->Config.VideoPath.Length > 0;
            if (wantShot || wantVideo)
            {
                bool shotDone = !wantShot || session->CliScreenshotCompleted != 0 || session->RenderFrameIndex > (ulong)session->Config.ScreenshotFrame + 2UL;
                bool videoDone = !wantVideo || session->CliVideoCompleted != 0;
                if (shotDone && videoDone)
                {
                    session->ShouldExit = 1;
                }
            }
        }
    }

    private static string ResolveSessionOutputPath(AgentTestSession* session, string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || Path.IsPathRooted(rawPath))
        {
            return rawPath;
        }

        string baseDir = session->Config.OutputDir.Length > 0
            ? session->Config.OutputDir.ToString()
            : (session->HasScript != 0 && session->Script.OutputDir.Length > 0
                ? session->Script.OutputDir.ToString()
                : string.Empty);

        return string.IsNullOrEmpty(baseDir) ? rawPath : Path.Combine(baseDir, rawPath);
    }

    private static void CleanupSessionOnInitFailure(AgentTestSession* session)
    {
        if (session->HasScript != 0)
        {
            session->Script.Dispose();
            session->HasScript = 0;
        }

        if (session->IsRecordingInput != 0)
        {
            session->Recorder.Dispose();
            session->IsRecordingInput = 0;
        }

        if (session->IsReplayingInput != 0)
        {
            session->Replayer.Dispose();
            session->IsReplayingInput = 0;
        }
    }

    private static bool ParseActionObject(
        ref Utf8JsonReader reader,
        int fixedFps,
        ref int cursorFrame,
        out AgentScriptAction action,
        out string error)
    {
        action = default;
        error = string.Empty;

        string typeName = string.Empty;
        string keyOrBtnName = string.Empty;
        string axisName = string.Empty;
        string pathOrText = string.Empty;
        string modeName = string.Empty;

        bool hasAtFrame = false;
        int atFrame = cursorFrame;
        bool hasDuration = false;
        int durationFrames = 1;
        bool hasKeyNum = false;
        int keyNum = 0;
        bool hasMouseBtnNum = false;
        int mouseBtnNum = 0;
        int slot = 0;
        int finger = 1;
        long touchDev = 1L;
        float x = 0f;
        float y = 0f;
        float toX = 0f;
        float toY = 0f;
        bool hasPos = false;
        bool hasTo = false;
        float value = 0f;
        bool hasValue = false;
        float seconds = 0f;
        uint width = 0u;
        uint height = 0u;
        int fps = 0;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            string prop = reader.GetString() ?? string.Empty;
            if (!reader.Read())
            {
                break;
            }

            switch (prop)
            {
                case "type":
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        typeName = reader.GetString() ?? string.Empty;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "at_frame":
                case "frame":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int af))
                    {
                        atFrame = Math.Max(0, af);
                        hasAtFrame = true;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "at_seconds":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out double asec) && double.IsFinite(asec))
                    {
                        atFrame = SecondsToClampedFrames(asec, fixedFps);
                        hasAtFrame = true;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "duration_frames":
                case "frames":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int df))
                    {
                        durationFrames = Math.Max(0, df);
                        hasDuration = true;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "duration_seconds":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out double dsec) && double.IsFinite(dsec))
                    {
                        durationFrames = SecondsToClampedFrames(dsec, fixedFps);
                        hasDuration = true;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "seconds":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float sec) && float.IsFinite(sec))
                    {
                        seconds = Math.Max(0f, sec);
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "key":
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        keyOrBtnName = reader.GetString() ?? string.Empty;
                        hasKeyNum = false;
                    }
                    else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int kn))
                    {
                        keyNum = kn;
                        hasKeyNum = true;
                        keyOrBtnName = kn.ToString(CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "button":
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        keyOrBtnName = reader.GetString() ?? string.Empty;
                    }
                    else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int bn))
                    {
                        mouseBtnNum = bn;
                        hasMouseBtnNum = true;
                        keyOrBtnName = bn.ToString(CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "axis":
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        axisName = reader.GetString() ?? string.Empty;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "slot":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int sl))
                    {
                        slot = Math.Clamp(sl, 0, InputState.MaxGamepads - 1);
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "finger":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int fg))
                    {
                        finger = fg;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "device":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long dv))
                    {
                        touchDev = dv;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "x":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float fx) && float.IsFinite(fx))
                    {
                        x = fx;
                        hasPos = true;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "y":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float fy) && float.IsFinite(fy))
                    {
                        y = fy;
                        hasPos = true;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "to_x":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float tx) && float.IsFinite(tx))
                    {
                        toX = tx;
                        hasTo = true;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "to_y":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float ty) && float.IsFinite(ty))
                    {
                        toY = ty;
                        hasTo = true;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "value":
                case "pressure":
                case "wheel_y":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out float fv) && float.IsFinite(fv))
                    {
                        value = fv;
                        hasValue = true;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "path":
                case "text":
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        pathOrText = reader.GetString() ?? string.Empty;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "mode":
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        modeName = reader.GetString() ?? string.Empty;
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "width":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetUInt32(out uint aw))
                    {
                        width = Math.Clamp(aw, 0u, 8192u);
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "height":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetUInt32(out uint ah))
                    {
                        height = Math.Clamp(ah, 0u, 8192u);
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                case "fps":
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int afps) && afps > 0)
                    {
                        fps = Math.Clamp(afps, 1, 120);
                    }
                    else
                    {
                        reader.Skip();
                    }

                    break;

                default:
                    reader.Skip();
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(typeName))
        {
            error = "Script action is missing required 'type' field.";
            return false;
        }

        if (hasAtFrame)
        {
            cursorFrame = atFrame;
        }

        action.StartFrame = atFrame;
        action.DurationFrames = durationFrames;
        action.Slot = (byte)slot;
        action.HasPosition = (byte)(hasPos ? 1 : 0);
        action.X = x;
        action.Y = y;
        action.ToX = hasTo ? toX : x;
        action.ToY = hasTo ? toY : y;
        action.Value = value;
        action.Seconds = seconds;
        action.Width = width;
        action.Height = height;
        action.Fps = fps;
        action.PathOrText = FixedString256.From(pathOrText.AsSpan());

        switch (typeName.ToLowerInvariant())
        {
            case "wait":
            case "wait_frames":
            case "wait_seconds":
                action.Kind = AgentScriptActionKind.Wait;
                int waitFrames = hasDuration ? durationFrames : (seconds > 0f ? SecondsToClampedFrames(seconds, fixedFps) : 1);
                long nextCursor = (long)atFrame + Math.Max(0, waitFrames);
                cursorFrame = (int)Math.Clamp(nextCursor, 0L, 1_000_000_000L);
                return true;

            case "key_down":
                if (!TryResolveActionKey(keyOrBtnName, hasKeyNum, keyNum, out KeyCode kd))
                {
                    error = $"Unknown key '{keyOrBtnName}' in key_down action.";
                    return false;
                }

                action.Kind = AgentScriptActionKind.KeyDown;
                action.KeyOrButton = (int)kd;
                return true;

            case "key_up":
                if (!TryResolveActionKey(keyOrBtnName, hasKeyNum, keyNum, out KeyCode ku))
                {
                    error = $"Unknown key '{keyOrBtnName}' in key_up action.";
                    return false;
                }

                action.Kind = AgentScriptActionKind.KeyUp;
                action.KeyOrButton = (int)ku;
                return true;

            case "key_tap":
            case "key_hold":
                if (!TryResolveActionKey(keyOrBtnName, hasKeyNum, keyNum, out KeyCode kh))
                {
                    error = $"Unknown key '{keyOrBtnName}' in {typeName} action.";
                    return false;
                }

                action.Kind = AgentScriptActionKind.KeyHold;
                action.KeyOrButton = (int)kh;
                action.DurationFrames = Math.Max(1, durationFrames);
                return true;

            case "mouse_move":
                action.Kind = AgentScriptActionKind.MouseMove;
                action.DurationFrames = Math.Max(1, durationFrames);
                return true;

            case "mouse_down":
                if (!TryParseMouseButton(keyOrBtnName, hasMouseBtnNum, mouseBtnNum, out int mdBtn))
                {
                    error = $"Unknown mouse button '{keyOrBtnName}' in mouse_down action.";
                    return false;
                }

                action.Kind = AgentScriptActionKind.MouseDown;
                action.KeyOrButton = mdBtn;
                return true;

            case "mouse_up":
                if (!TryParseMouseButton(keyOrBtnName, hasMouseBtnNum, mouseBtnNum, out int muBtn))
                {
                    error = $"Unknown mouse button '{keyOrBtnName}' in mouse_up action.";
                    return false;
                }

                action.Kind = AgentScriptActionKind.MouseUp;
                action.KeyOrButton = muBtn;
                return true;

            case "mouse_click":
                if (!TryParseMouseButton(keyOrBtnName, hasMouseBtnNum, mouseBtnNum, out int mcBtn))
                {
                    error = $"Unknown mouse button '{keyOrBtnName}' in mouse_click action.";
                    return false;
                }

                action.Kind = AgentScriptActionKind.MouseClick;
                action.KeyOrButton = mcBtn;
                action.DurationFrames = Math.Max(1, durationFrames);
                return true;

            case "mouse_wheel":
                action.Kind = AgentScriptActionKind.MouseWheel;
                return true;

            case "gamepad_down":
                if (!TryParseGamepadButton(keyOrBtnName.AsSpan(), out GamepadButton gpd))
                {
                    error = $"Unknown gamepad button '{keyOrBtnName}'.";
                    return false;
                }

                action.Kind = AgentScriptActionKind.GamepadDown;
                action.KeyOrButton = (int)gpd;
                return true;

            case "gamepad_up":
                if (!TryParseGamepadButton(keyOrBtnName.AsSpan(), out GamepadButton gpuBtn))
                {
                    error = $"Unknown gamepad button '{keyOrBtnName}'.";
                    return false;
                }

                action.Kind = AgentScriptActionKind.GamepadUp;
                action.KeyOrButton = (int)gpuBtn;
                return true;

            case "gamepad_button":
            case "gamepad_tap":
                if (!TryParseGamepadButton(keyOrBtnName.AsSpan(), out GamepadButton gpb))
                {
                    error = $"Unknown gamepad button '{keyOrBtnName}'.";
                    return false;
                }

                action.Kind = AgentScriptActionKind.GamepadButton;
                action.KeyOrButton = (int)gpb;
                action.DurationFrames = Math.Max(1, durationFrames);
                return true;

            case "gamepad_axis":
                if (!TryParseGamepadAxis(axisName.AsSpan(), out GamepadAxis gpa))
                {
                    error = $"Unknown gamepad axis '{axisName}'.";
                    return false;
                }

                action.Kind = AgentScriptActionKind.GamepadAxis;
                action.AxisOrFinger = (int)gpa;
                action.DurationFrames = hasDuration ? durationFrames : 1;
                return true;

            case "touch":
            case "touch_tap":
            case "touch_drag":
                action.Kind = AgentScriptActionKind.Touch;
                action.TouchDeviceId = touchDev;
                action.AxisOrFinger = finger;
                action.Value = hasValue ? value : 1f;
                action.DurationFrames = Math.Max(1, durationFrames);
                return true;

            case "text_input":
                action.Kind = AgentScriptActionKind.TextInput;
                return true;

            case "screenshot":
                if (string.IsNullOrWhiteSpace(pathOrText))
                {
                    error = "screenshot action requires a non-empty 'path'.";
                    return false;
                }

                action.Kind = AgentScriptActionKind.Screenshot;
                return true;

            case "start_video":
                if (string.IsNullOrWhiteSpace(pathOrText))
                {
                    error = "start_video action requires a non-empty 'path'.";
                    return false;
                }

                action.Kind = AgentScriptActionKind.StartVideo;
                action.VideoMode = (byte)ParseVideoMode(modeName);
                return true;

            case "stop_video":
                action.Kind = AgentScriptActionKind.StopVideo;
                return true;

            case "exit":
                action.Kind = AgentScriptActionKind.Exit;
                return true;

            default:
                error = $"Unknown agent script action type '{typeName}'.";
                return false;
        }
    }

    private static int SecondsToClampedFrames(double seconds, int fixedFps)
    {
        if (!double.IsFinite(seconds) || seconds <= 0.0 || fixedFps <= 0)
        {
            return 0;
        }

        double scaled = Math.Round(seconds * fixedFps);
        return (int)Math.Clamp(scaled, 0.0, 1_000_000_000.0);
    }

    private static bool TryResolveActionKey(string name, bool hasKeyNum, int keyNum, out KeyCode key)
    {
        if (hasKeyNum)
        {
            if (keyNum > 0 && keyNum < 512)
            {
                key = (KeyCode)keyNum;
                return true;
            }

            key = KeyCode.Unknown;
            return false;
        }

        return TryParseKeyCode(name.AsSpan(), out key);
    }

    private static bool TryParseMouseButton(string name, bool hasNum, int num, out int button)
    {
        if (hasNum)
        {
            if (num >= 0 && num < 32)
            {
                button = num;
                return true;
            }

            button = 0;
            return false;
        }

        ReadOnlySpan<char> s = name.AsSpan().Trim();
        if (s.IsEmpty || s.Equals("left", StringComparison.OrdinalIgnoreCase))
        {
            button = 0;
            return true;
        }

        if (s.Equals("middle", StringComparison.OrdinalIgnoreCase))
        {
            button = 1;
            return true;
        }

        if (s.Equals("right", StringComparison.OrdinalIgnoreCase))
        {
            button = 2;
            return true;
        }

        if (IsAsciiDigitsOnly(s) && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) && parsed >= 0 && parsed < 32)
        {
            button = parsed;
            return true;
        }

        button = 0;
        return false;
    }

    private static VideoOutputMode ParseVideoMode(string mode)
    {
        return mode.ToLowerInvariant() switch
        {
            "mp4" or "ffmpeg_mp4" => VideoOutputMode.FfmpegMp4,
            "webm" or "ffmpeg_webm" => VideoOutputMode.FfmpegWebm,
            "contact_sheet" or "contact_sheet_only" => VideoOutputMode.ContactSheetOnly,
            "frames" or "contact_sheet_and_frames" => VideoOutputMode.ContactSheetAndFrames,
            _ => VideoOutputMode.Auto,
        };
    }

    private static void ApplyEnvVarPath(string name, ref FixedString256 dst)
    {
        string? val = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrWhiteSpace(val))
        {
            dst = FixedString256.From(val.Trim().AsSpan());
        }
    }

    private static bool TryReadEnvInt(string name, out int value)
    {
        value = 0;
        string? raw = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(raw) && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadEnvUInt(string name, out uint value)
    {
        value = 0u;
        string? raw = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(raw) && uint.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadEnvFloat(string name, out float value)
    {
        value = 0f;
        string? raw = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(raw) &&
               float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
               float.IsFinite(value);
    }

    private static bool TryReadEnvBool(string name, out bool value)
    {
        value = false;
        string? raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        value = ParseBoolString(raw.Trim());
        return true;
    }

    private static bool ParseBoolString(string raw)
        => raw.Equals("1", StringComparison.OrdinalIgnoreCase) ||
           raw.Equals("true", StringComparison.OrdinalIgnoreCase) ||
           raw.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
           raw.Equals("on", StringComparison.OrdinalIgnoreCase);

    private static bool TryTakeArgValue(string[] args, ref int index, string? inlineVal, out string value)
    {
        if (inlineVal != null)
        {
            value = inlineVal;
            return value.Length > 0;
        }

        if (index + 1 < args.Length)
        {
            value = args[++index];
            return value.Length > 0;
        }

        value = string.Empty;
        return false;
    }
}
