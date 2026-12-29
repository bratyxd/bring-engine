using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using BringEngine.Core.Memory;

namespace BringEngine.Assets.Data;

/// <summary>
/// Default studio workspace selected when opening a Bring Engine project manifest (<c>.bproj</c>).
/// </summary>
public enum BringProjectWorkspace : byte
{
    Level = 0,
    Vfx = 1,
    Ui = 2,
}

/// <summary>
/// Fixed-capacity unmanaged buffer holding relative or absolute editor plugin paths (<c>.csproj</c> or <c>.dll</c>)
/// declared in a project's <c>.bproj</c> <c>"editor_plugins"</c> array.
/// </summary>
[InlineArray(BringProjectData.MaxEditorPlugins)]
public struct EditorPluginPathBuffer
{
    private FixedString256 _element0;
}

/// <summary>
/// Unmanaged Bring Engine project manifest (<c>.bproj</c>) matching Unreal-style per-project descriptors.
/// Parsed and written via zero-reflection <see cref="Utf8JsonReader"/>/<see cref="Utf8JsonWriter"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct BringProjectData
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxEditorPlugins = 16;

    public int SchemaVersion;
    public FixedString64 Name;
    public FixedString64 EngineVersion;
    public FixedString256 ProjectFile;
    public FixedString256 GameExe;
    /// <summary>
    /// Deprecated v1 manifest field kept only for backwards-compatible deserialization.
    /// Ignored at runtime and omitted by <see cref="BringProjectSystem.SerializeToUtf8"/>;
    /// Bring Engine and BringEditor always use the canonical <c>assets/</c> directory.
    /// </summary>
    public FixedString256 AssetsDir;

    /// <summary>
    /// Deprecated v1 manifest field kept only for backwards-compatible deserialization.
    /// Ignored at runtime and omitted by <see cref="BringProjectSystem.SerializeToUtf8"/>;
    /// Bring Engine and BringEditor always use the canonical <c>raw_assets/</c> directory.
    /// </summary>
    public FixedString256 RawAssetsDir;
    public FixedString256 StartupScene;
    public BringProjectWorkspace DefaultWorkspace;
    public EditorPluginPathBuffer EditorPlugins;
    public int EditorPluginCount;

    public static BringProjectData Default => new BringProjectData
    {
        SchemaVersion = CurrentSchemaVersion,
        Name = FixedString64.From("Untitled"),
        EngineVersion = FixedString64.From(BringProjectSystem.NormalizeEngineVersionSpan(EngineInfo.Version.AsSpan())),
        ProjectFile = default,
        GameExe = default,
        AssetsDir = FixedString256.From("assets"),
        RawAssetsDir = FixedString256.From("raw_assets"),
        StartupScene = default,
        DefaultWorkspace = BringProjectWorkspace.Level,
        EditorPlugins = default,
        EditorPluginCount = 0,
    };

    public bool TryAddEditorPlugin(ReadOnlySpan<char> path)
    {
        ReadOnlySpan<char> trimmed = path.Trim();
        if (trimmed.IsEmpty || trimmed.IndexOf('\0') >= 0 || EditorPluginCount < 0 || EditorPluginCount >= MaxEditorPlugins)
        {
            return false;
        }

        EditorPlugins[EditorPluginCount++] = FixedString256.From(trimmed);
        return true;
    }

    public readonly FixedString256 GetEditorPlugin(int index)
    {
        if (index < 0 || index >= EditorPluginCount || index >= MaxEditorPlugins)
        {
            return default;
        }

        return Unsafe.Add(ref Unsafe.AsRef(in EditorPlugins[0]), index);
    }

    public void ClearEditorPlugins()
    {
        EditorPlugins = default;
        EditorPluginCount = 0;
    }
}

/// <summary>
/// Zero-reflection loader, atomic writer, discovery, and target executable/project detector for <c>.bproj</c> manifests.
/// </summary>
public static class BringProjectSystem
{
    private static readonly string[] s_ignoredExecutableStems =
    {
        "BringEditor",
        "BringPacker",
        "BringRig2D",
        "BringHub",
        "SimTests",
        "createdump",
    };

    private static readonly string[] s_ignoredCsprojFileNames =
    {
        "BringEngine.csproj",
        "BringEngine.Tests.csproj",
        "SimTests.csproj",
        "BringEditor.csproj",
        "BringEditor.Sdk.csproj",
        "BringPacker.csproj",
        "BringRig2D.csproj",
    };

    private static readonly string[] s_nonRunnableUnixExtensions =
    {
        ".dll",
        ".so",
        ".dylib",
        ".pdb",
        ".json",
        ".bpack",
        ".hlsl",
        ".txt",
        ".exe",
        ".bproj",
        ".csproj",
        ".xml",
        ".md",
    };

    /// <summary>
    /// Trims whitespace and strips an optional leading <c>'v'</c>/<c>'V'</c> prefix from an engine version string.
    /// </summary>
    public static string NormalizeEngineVersion(ReadOnlySpan<char> raw)
    {
        ReadOnlySpan<char> normalized = NormalizeEngineVersionSpan(raw);
        return normalized.IsEmpty ? string.Empty : normalized.ToString();
    }

    internal static ReadOnlySpan<char> NormalizeEngineVersionSpan(ReadOnlySpan<char> raw)
    {
        ReadOnlySpan<char> trimmed = raw.Trim();
        if (trimmed.Length > 0 && (trimmed[0] == 'v' || trimmed[0] == 'V'))
        {
            trimmed = trimmed.Slice(1).TrimStart();
        }

        return trimmed;
    }

    /// <summary>
    /// Validates that a normalized engine version contains only path-safe characters (<c>[0-9A-Za-z._+-]</c>),
    /// does not start with <c>'.'</c>, and does not contain <c>".."</c>.
    /// </summary>
    public static bool IsValidEngineVersion(ReadOnlySpan<char> normalized)
    {
        if (normalized.IsEmpty || normalized[0] == '.')
        {
            return false;
        }

        bool prevDot = false;
        for (int i = 0; i < normalized.Length; i++)
        {
            char c = normalized[i];
            bool allowed = (c >= '0' && c <= '9') ||
                           (c >= 'A' && c <= 'Z') ||
                           (c >= 'a' && c <= 'z') ||
                           c == '.' ||
                           c == '_' ||
                           c == '+' ||
                           c == '-';
            if (!allowed)
            {
                return false;
            }

            if (c == '.')
            {
                if (prevDot)
                {
                    return false;
                }

                prevDot = true;
            }
            else
            {
                prevDot = false;
            }
        }

        return true;
    }

    /// <summary>
    /// Formats a normalized version into a GitHub Release tag (<c>"v" + normalized</c>), or empty if blank or invalid.
    /// </summary>
    public static string FormatReleaseTag(ReadOnlySpan<char> version)
    {
        ReadOnlySpan<char> normalized = NormalizeEngineVersionSpan(version);
        if (!IsValidEngineVersion(normalized))
        {
            return string.Empty;
        }

        return "v" + normalized.ToString();
    }

    /// <summary>
    /// Parses a UTF-8 JSON <c>.bproj</c> manifest without reflection, tolerating an optional UTF-8 BOM,
    /// JSON comments, trailing commas, and unknown future fields.
    /// </summary>
    public static bool TryLoadFromBytes(ReadOnlySpan<byte> utf8, out BringProjectData data, out string error)
    {
        data = default;
        error = string.Empty;

        ReadOnlySpan<byte> span = AuthoringJsonHelper.StripUtf8Bom(utf8);
        if (span.IsEmpty)
        {
            error = "Project manifest (.bproj) JSON is empty.";
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(span, isFinalBlock: true, state: new JsonReaderState(AuthoringJsonHelper.ReaderOptions));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                error = "Project manifest (.bproj) JSON root must be an object.";
                return false;
            }

            BringProjectData result = BringProjectData.Default;
            bool sawEndObject = false;
            bool hasName = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    sawEndObject = true;
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Unexpected token in project manifest (.bproj) JSON object.";
                    return false;
                }

                if (reader.ValueTextEquals("schema_version"u8))
                {
                    if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out int version) || version < 1)
                    {
                        error = "Invalid 'schema_version' in project manifest (.bproj) JSON (must be an integer >= 1).";
                        return false;
                    }

                    result.SchemaVersion = version;
                }
                else if (reader.ValueTextEquals("name"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                    {
                        error = "Invalid 'name' in project manifest (.bproj) JSON (expected non-empty string).";
                        return false;
                    }

                    string rawName = reader.GetString() ?? string.Empty;
                    ReadOnlySpan<char> trimmedName = rawName.AsSpan().Trim();
                    if (trimmedName.IsEmpty)
                    {
                        error = "Project manifest (.bproj) 'name' must not be empty.";
                        return false;
                    }

                    result.Name = FixedString64.From(trimmedName);
                    hasName = true;
                }
                else if (reader.ValueTextEquals("engine_version"u8))
                {
                    if (!reader.Read())
                    {
                        error = "Unexpected end of project manifest (.bproj) JSON while reading 'engine_version'.";
                        return false;
                    }

                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        result.EngineVersion = default;
                    }
                    else if (reader.TokenType == JsonTokenType.String)
                    {
                        string rawVersion = reader.GetString() ?? string.Empty;
                        ReadOnlySpan<char> normalizedVersion = NormalizeEngineVersionSpan(rawVersion.AsSpan());
                        if (normalizedVersion.IsEmpty)
                        {
                            result.EngineVersion = default;
                        }
                        else
                        {
                            if (!IsValidEngineVersion(normalizedVersion))
                            {
                                error = $"Invalid 'engine_version' '{rawVersion}' in project manifest (.bproj) JSON (allowed characters: [0-9A-Za-z._+-], no leading '.' or '..').";
                                return false;
                            }

                            result.EngineVersion = FixedString64.From(normalizedVersion);
                        }
                    }
                    else
                    {
                        error = "Invalid 'engine_version' in project manifest (.bproj) JSON (expected string or null).";
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("project_file"u8))
                {
                    if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref reader, out result.ProjectFile, out _))
                    {
                        error = "Invalid 'project_file' in project manifest (.bproj) JSON.";
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("game_exe"u8))
                {
                    if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref reader, out result.GameExe, out _))
                    {
                        error = "Invalid 'game_exe' in project manifest (.bproj) JSON.";
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("assets_dir"u8))
                {
                    if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref reader, out result.AssetsDir, out _))
                    {
                        error = "Invalid 'assets_dir' in project manifest (.bproj) JSON.";
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("raw_assets_dir"u8))
                {
                    if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref reader, out result.RawAssetsDir, out _))
                    {
                        error = "Invalid 'raw_assets_dir' in project manifest (.bproj) JSON.";
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("startup_scene"u8))
                {
                    if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString256(ref reader, out result.StartupScene, out _))
                    {
                        error = "Invalid 'startup_scene' in project manifest (.bproj) JSON.";
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("default_workspace"u8))
                {
                    if (!reader.Read() || !TryReadWorkspace(ref reader, out result.DefaultWorkspace))
                    {
                        error = "Invalid 'default_workspace' in project manifest (.bproj) JSON (expected 'level', 'vfx', or 'ui').";
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("editor_plugins"u8))
                {
                    if (!reader.Read())
                    {
                        error = "Unexpected end of project manifest (.bproj) JSON while reading 'editor_plugins'.";
                        return false;
                    }

                    if (!TryReadEditorPlugins(ref reader, ref result, out error))
                    {
                        return false;
                    }
                }
                else
                {
                    if (!reader.Read())
                    {
                        error = "Unexpected end of project manifest (.bproj) JSON.";
                        return false;
                    }

                    reader.Skip();
                }
            }

            if (!sawEndObject)
            {
                error = "Unexpected end of project manifest (.bproj) JSON object.";
                return false;
            }

            if (!AuthoringJsonHelper.EnsureNoTrailingTokens(ref reader, out error))
            {
                return false;
            }

            if (!hasName || result.Name.Length <= 0)
            {
                error = "Project manifest (.bproj) is missing a non-empty 'name'.";
                return false;
            }

            data = result;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidDataException)
        {
            data = default;
            error = $"Failed to parse project manifest (.bproj) JSON: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Loads a <c>.bproj</c> manifest from disk.
    /// </summary>
    public static bool TryLoadFromFile(string path, out BringProjectData data, out string error)
    {
        data = default;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Project manifest (.bproj) file path is null or empty.";
            return false;
        }

        if (!File.Exists(path))
        {
            error = $"Project manifest (.bproj) file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return TryLoadFromBytes(bytes, out data, out error);
        }
        catch (Exception ex)
        {
            error = $"Failed to read project manifest (.bproj) file '{path}': {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Deterministically scans <paramref name="projectDir"/> root for <c>*.bproj</c> sorted with
    /// <see cref="StringComparer.OrdinalIgnoreCase"/> and loads the first match.
    /// If no <c>*.bproj</c> file exists, returns <see langword="false"/> with empty <paramref name="bprojPath"/> and an error message.
    /// If a <c>*.bproj</c> file is found but fails to parse, returns <see langword="false"/> with <paramref name="bprojPath"/>
    /// set to the discovered file path and a non-empty <paramref name="error"/>.
    /// </summary>
    public static bool TryFindInDirectory(string projectDir, out string bprojPath, out BringProjectData data, out string error)
    {
        bprojPath = string.Empty;
        data = default;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(projectDir))
        {
            error = "Project directory path is null or empty.";
            return false;
        }

        string fullDir;
        try
        {
            fullDir = Path.GetFullPath(projectDir);
        }
        catch (Exception ex)
        {
            error = $"Invalid project directory path '{projectDir}': {ex.Message}";
            return false;
        }

        if (!Directory.Exists(fullDir))
        {
            error = $"Project directory not found: '{fullDir}'.";
            return false;
        }

        try
        {
            string[] candidates = Directory.GetFiles(fullDir, "*.bproj", SearchOption.TopDirectoryOnly);
            if (candidates.Length == 0)
            {
                error = $"No .bproj manifest found in '{fullDir}'.";
                return false;
            }

            SortPathsDeterministically(candidates);
            bprojPath = Path.GetFullPath(candidates[0]);
            return TryLoadFromFile(bprojPath, out data, out error);
        }
        catch (Exception ex)
        {
            bprojPath = string.Empty;
            data = default;
            error = $"Failed to scan project directory '{fullDir}': {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Serializes <paramref name="data"/> to indented UTF-8 JSON without a byte-order mark (BOM).
    /// Deprecated v1 directory fields (<c>assets_dir</c>, <c>raw_assets_dir</c>) are intentionally omitted
    /// because Bring Engine and BringEditor always use the canonical 3-folder layout (<c>raw_assets/</c>, <c>assets/</c>, <c>bundles/</c>).
    /// </summary>
    public static byte[] SerializeToUtf8(in BringProjectData data, bool indented = true)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schema_version"u8, data.SchemaVersion >= 1 ? data.SchemaVersion : BringProjectData.CurrentSchemaVersion);
            AuthoringJsonHelper.WriteFixedString64(writer, "name"u8, in data.Name);

            string normalizedVersion = NormalizeEngineVersion(data.EngineVersion.ToString().AsSpan());
            writer.WriteString("engine_version"u8, normalizedVersion);

            AuthoringJsonHelper.WriteFixedString256(writer, "project_file"u8, in data.ProjectFile);
            AuthoringJsonHelper.WriteFixedString256(writer, "game_exe"u8, in data.GameExe);
            AuthoringJsonHelper.WriteFixedString256(writer, "startup_scene"u8, in data.StartupScene);
            writer.WriteString("default_workspace"u8, WorkspaceToUtf8(data.DefaultWorkspace));

            int clampedPluginCount = Math.Clamp(data.EditorPluginCount, 0, BringProjectData.MaxEditorPlugins);
            int validPluginCount = 0;
            for (int i = 0; i < clampedPluginCount; i++)
            {
                if (Unsafe.Add(ref Unsafe.AsRef(in data.EditorPlugins[0]), i).Length > 0)
                {
                    validPluginCount++;
                }
            }

            if (validPluginCount > 0)
            {
                writer.WriteStartArray("editor_plugins"u8);
                for (int i = 0; i < clampedPluginCount; i++)
                {
                    ref FixedString256 pluginPath = ref Unsafe.Add(ref Unsafe.AsRef(in data.EditorPlugins[0]), i);
                    if (pluginPath.Length > 0)
                    {
                        writer.WriteStringValue(pluginPath.AsUtf8Span());
                    }
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Atomically writes <paramref name="data"/> as UTF-8 JSON (without BOM) using a same-directory temporary file and rename.
    /// </summary>
    public static void SaveToFile(string path, in BringProjectData data, bool indented = true)
    {
        byte[] bytes = SerializeToUtf8(in data, indented);
        AuthoringJsonHelper.AtomicWriteAllBytes(path, bytes);
    }

    /// <summary>
    /// Resolves a project-relative or absolute path into a normalized full path, tolerating cross-OS path separators.
    /// </summary>
    public static bool TryResolveProjectPath(string projectRoot, ReadOnlySpan<char> relativeOrAbsolute, out string fullPath)
    {
        fullPath = string.Empty;
        ReadOnlySpan<char> trimmed = relativeOrAbsolute.Trim();
        if (trimmed.IsEmpty || trimmed.IndexOf('\0') >= 0)
        {
            return false;
        }

        try
        {
            string raw = trimmed.ToString();
            if (!OperatingSystem.IsWindows() && raw.IndexOf('\\') >= 0)
            {
                raw = raw.Replace('\\', '/');
            }

            if (Path.IsPathRooted(raw))
            {
                fullPath = Path.GetFullPath(raw);
                return true;
            }

            if (string.IsNullOrWhiteSpace(projectRoot) || projectRoot.IndexOf('\0') >= 0)
            {
                return false;
            }

            fullPath = Path.GetFullPath(Path.Combine(projectRoot, raw));
            return true;
        }
        catch
        {
            fullPath = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="filePath"/> exists on disk and is runnable on the current OS
    /// (<c>.exe</c> on Windows; non-library/non-data file with a Unix execute bit on Linux/macOS/FreeBSD).
    /// </summary>
    public static bool IsPlatformRunnableFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        string fileName = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        }

        string ext = Path.GetExtension(fileName);
        for (int i = 0; i < s_nonRunnableUnixExtensions.Length; i++)
        {
            if (ext.Equals(s_nonRunnableUnixExtensions[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (fileName.Contains(".so.", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            try
            {
                UnixFileMode mode = File.GetUnixFileMode(filePath);
                return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Detects the target game executable from <see cref="BringProjectData.GameExe"/> or by scanning
    /// <c>dist/</c> (and current-OS RID subdirectories) while skipping Bring Engine tool binaries.
    /// </summary>
    public static bool TryDetectGameExecutable(string projectRoot, in BringProjectData data, out string exePath)
    {
        exePath = string.Empty;

        // 1. Explicit game_exe configured in the manifest (must exist and be runnable on the current OS)
        if (data.GameExe.Length > 0 &&
            TryResolveProjectPath(projectRoot, data.GameExe.ToString().AsSpan(), out string explicitExe) &&
            File.Exists(explicitExe) &&
            IsPlatformRunnableFile(explicitExe))
        {
            exePath = explicitExe;
            return true;
        }

        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return false;
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(projectRoot);
        }
        catch
        {
            return false;
        }

        var expectedStems = BuildExpectedExecutableStems(in data);

        string distRoot = Path.Combine(fullRoot, "dist");
        if (Directory.Exists(distRoot))
        {
            var distDirs = new List<string>(3) { distRoot };
            AddCurrentOsRidSubdirs(distDirs, distRoot, tailSubdir: null);
            if (TryFindRunnableInDirectories(distDirs, expectedStems, out exePath))
            {
                return true;
            }
        }

        // Fallback: dotnet publish -c Release -r <rid> outputs under bin/Release/net10.0/<rid>/publish
        string binPublishRoot = Path.Combine(fullRoot, "bin", "Release", "net10.0");
        if (Directory.Exists(binPublishRoot))
        {
            var publishDirs = new List<string>(2);
            AddCurrentOsRidSubdirs(publishDirs, binPublishRoot, tailSubdir: "publish");
            if (publishDirs.Count > 0 && TryFindRunnableInDirectories(publishDirs, expectedStems, out exePath))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddCurrentOsRidSubdirs(List<string> dirs, string rootDir, string? tailSubdir)
    {
        if (OperatingSystem.IsWindows())
        {
            AddDirectoryIfExists(dirs, tailSubdir == null ? Path.Combine(rootDir, "win-x64") : Path.Combine(rootDir, "win-x64", tailSubdir));
            AddDirectoryIfExists(dirs, tailSubdir == null ? Path.Combine(rootDir, "win-arm64") : Path.Combine(rootDir, "win-arm64", tailSubdir));
        }
        else if (OperatingSystem.IsMacOS())
        {
            AddDirectoryIfExists(dirs, tailSubdir == null ? Path.Combine(rootDir, "osx-arm64") : Path.Combine(rootDir, "osx-arm64", tailSubdir));
            AddDirectoryIfExists(dirs, tailSubdir == null ? Path.Combine(rootDir, "osx-x64") : Path.Combine(rootDir, "osx-x64", tailSubdir));
        }
        else
        {
            AddDirectoryIfExists(dirs, tailSubdir == null ? Path.Combine(rootDir, "linux-x64") : Path.Combine(rootDir, "linux-x64", tailSubdir));
            AddDirectoryIfExists(dirs, tailSubdir == null ? Path.Combine(rootDir, "linux-arm64") : Path.Combine(rootDir, "linux-arm64", tailSubdir));
        }
    }

    private static bool TryFindRunnableInDirectories(List<string> searchDirs, List<string> expectedStems, out string exePath)
    {
        exePath = string.Empty;

        // Pass 1: Prefer a runnable binary matching the expected stem derived from ProjectFile or Name
        if (expectedStems.Count > 0)
        {
            for (int d = 0; d < searchDirs.Count; d++)
            {
                if (TryFindRunnableInDirectory(searchDirs[d], expectedStems, out exePath))
                {
                    return true;
                }
            }
        }

        // Pass 2: Fall back to the first runnable non-tool binary
        for (int d = 0; d < searchDirs.Count; d++)
        {
            if (TryFindRunnableInDirectory(searchDirs[d], expectedStems: null, out exePath))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Detects the target game <c>.csproj</c> from <see cref="BringProjectData.ProjectFile"/> or by scanning
    /// <c>src/*.csproj</c>, <c>src/*/*.csproj</c>, and root <c>*.csproj</c> while skipping engine/tool/test projects.
    /// </summary>
    public static bool TryDetectGameCsproj(string projectRoot, in BringProjectData data, out string csprojPath)
    {
        csprojPath = string.Empty;

        // 1. Explicit project_file configured in the manifest
        if (data.ProjectFile.Length > 0 &&
            TryResolveProjectPath(projectRoot, data.ProjectFile.ToString().AsSpan(), out string explicitProj) &&
            explicitProj.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(explicitProj))
        {
            csprojPath = explicitProj;
            return true;
        }

        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return false;
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(projectRoot);
        }
        catch
        {
            return false;
        }

        if (!Directory.Exists(fullRoot))
        {
            return false;
        }

        string srcDir = Path.Combine(fullRoot, "src");
        if (Directory.Exists(srcDir))
        {
            if (TryFindGameCsprojInDirectory(srcDir, out csprojPath))
            {
                return true;
            }

            try
            {
                string[] subDirs = Directory.GetDirectories(srcDir);
                SortPathsDeterministically(subDirs);
                for (int i = 0; i < subDirs.Length; i++)
                {
                    string subName = Path.GetFileName(subDirs[i]);
                    if (subName.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                        subName.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                        subName.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (TryFindGameCsprojInDirectory(subDirs[i], out csprojPath))
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
        }

        return TryFindGameCsprojInDirectory(fullRoot, out csprojPath);
    }

    /// <summary>
    /// Returns the list of non-empty <c>"editor_plugins"</c> paths configured on <paramref name="data"/>.
    /// </summary>
    public static string[] GetEditorPluginPaths(in BringProjectData data)
    {
        int count = Math.Clamp(data.EditorPluginCount, 0, BringProjectData.MaxEditorPlugins);
        if (count <= 0)
        {
            return Array.Empty<string>();
        }

        var list = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            ref FixedString256 entry = ref Unsafe.Add(ref Unsafe.AsRef(in data.EditorPlugins[0]), i);
            if (entry.Length > 0)
            {
                string text = entry.ToString().Trim();
                if (text.Length > 0)
                {
                    list.Add(text);
                }
            }
        }

        return list.Count == 0 ? Array.Empty<string>() : list.ToArray();
    }

    private static bool TryReadEditorPlugins(ref Utf8JsonReader reader, ref BringProjectData target, out string error)
    {
        error = string.Empty;
        target.ClearEditorPlugins();

        if (reader.TokenType == JsonTokenType.Null)
        {
            return true;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            error = "Invalid 'editor_plugins' in project manifest (.bproj) JSON (expected an array of strings or null).";
            return false;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return true;
            }

            if (reader.TokenType != JsonTokenType.String)
            {
                error = "Invalid entry in 'editor_plugins' array in project manifest (.bproj) JSON (expected non-empty string).";
                return false;
            }

            string raw = reader.GetString() ?? string.Empty;
            ReadOnlySpan<char> trimmed = raw.AsSpan().Trim();
            if (trimmed.IsEmpty || trimmed.IndexOf('\0') >= 0)
            {
                error = "Project manifest (.bproj) 'editor_plugins' entries must be non-empty paths without NUL characters.";
                return false;
            }

            if (target.EditorPluginCount >= BringProjectData.MaxEditorPlugins)
            {
                error = $"Project manifest (.bproj) 'editor_plugins' exceeds maximum of {BringProjectData.MaxEditorPlugins} entries.";
                return false;
            }

            target.EditorPlugins[target.EditorPluginCount++] = FixedString256.From(trimmed);
        }

        error = "Unexpected end of project manifest (.bproj) JSON while reading 'editor_plugins' array.";
        return false;
    }

    private static bool TryReadWorkspace(ref Utf8JsonReader reader, out BringProjectWorkspace workspace)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            if (!reader.ValueIsEscaped && !reader.HasValueSequence)
            {
                ReadOnlySpan<byte> s = reader.ValueSpan;
                if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "level"u8))
                {
                    workspace = BringProjectWorkspace.Level;
                    return true;
                }

                if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "vfx"u8))
                {
                    workspace = BringProjectWorkspace.Vfx;
                    return true;
                }

                if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "ui"u8))
                {
                    workspace = BringProjectWorkspace.Ui;
                    return true;
                }

                workspace = default;
                return false;
            }

            string text = reader.GetString() ?? string.Empty;
            if (text.Equals("level", StringComparison.OrdinalIgnoreCase))
            {
                workspace = BringProjectWorkspace.Level;
                return true;
            }

            if (text.Equals("vfx", StringComparison.OrdinalIgnoreCase))
            {
                workspace = BringProjectWorkspace.Vfx;
                return true;
            }

            if (text.Equals("ui", StringComparison.OrdinalIgnoreCase))
            {
                workspace = BringProjectWorkspace.Ui;
                return true;
            }
        }

        workspace = default;
        return false;
    }

    private static ReadOnlySpan<byte> WorkspaceToUtf8(BringProjectWorkspace workspace) => workspace switch
    {
        BringProjectWorkspace.Vfx => "vfx"u8,
        BringProjectWorkspace.Ui => "ui"u8,
        _ => "level"u8,
    };

    private static void AddDirectoryIfExists(List<string> target, string dir)
    {
        if (Directory.Exists(dir))
        {
            target.Add(dir);
        }
    }

    private static List<string> BuildExpectedExecutableStems(in BringProjectData data)
    {
        var stems = new List<string>(3);

        if (data.ProjectFile.Length > 0)
        {
            string projFile = data.ProjectFile.ToString().Replace('\\', '/');
            string projStem = Path.GetFileNameWithoutExtension(projFile).Trim();
            AddUniqueStem(stems, projStem);
        }

        if (data.Name.Length > 0)
        {
            string rawName = data.Name.ToString().Trim();
            AddUniqueStem(stems, rawName);

            string compactName = StripWhitespace(rawName);
            AddUniqueStem(stems, compactName);
        }

        return stems;
    }

    private static void AddUniqueStem(List<string> stems, string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }

        for (int i = 0; i < stems.Count; i++)
        {
            if (stems[i].Equals(candidate, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        stems.Add(candidate);
    }

    private static string StripWhitespace(string value)
    {
        Span<char> buf = value.Length <= 128 ? stackalloc char[value.Length] : new char[value.Length];
        int written = 0;
        for (int i = 0; i < value.Length; i++)
        {
            if (!char.IsWhiteSpace(value[i]))
            {
                buf[written++] = value[i];
            }
        }

        return written == 0 ? string.Empty : new string(buf.Slice(0, written));
    }

    private static bool TryFindRunnableInDirectory(string dir, List<string>? expectedStems, out string exePath)
    {
        exePath = string.Empty;
        try
        {
            string[] files = Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly);
            SortPathsDeterministically(files);

            for (int i = 0; i < files.Length; i++)
            {
                string file = files[i];
                if (!IsRunnableGameBinary(file))
                {
                    continue;
                }

                if (expectedStems != null)
                {
                    string fileName = Path.GetFileName(file);
                    string stem = OperatingSystem.IsWindows()
                        ? Path.GetFileNameWithoutExtension(fileName)
                        : fileName;

                    bool matched = false;
                    for (int s = 0; s < expectedStems.Count; s++)
                    {
                        if (stem.Equals(expectedStems[s], StringComparison.OrdinalIgnoreCase))
                        {
                            matched = true;
                            break;
                        }
                    }

                    if (!matched)
                    {
                        continue;
                    }
                }

                exePath = Path.GetFullPath(file);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool IsRunnableGameBinary(string filePath)
    {
        string fileName = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        string stem = Path.GetFileNameWithoutExtension(fileName);
        for (int i = 0; i < s_ignoredExecutableStems.Length; i++)
        {
            if (stem.Equals(s_ignoredExecutableStems[i], StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals(s_ignoredExecutableStems[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return IsPlatformRunnableFile(filePath);
    }

    private static bool TryFindGameCsprojInDirectory(string dir, out string csprojPath)
    {
        csprojPath = string.Empty;
        try
        {
            string[] files = Directory.GetFiles(dir, "*.csproj", SearchOption.TopDirectoryOnly);
            SortPathsDeterministically(files);

            for (int i = 0; i < files.Length; i++)
            {
                string fileName = Path.GetFileName(files[i]);
                if (IsIgnoredCsproj(fileName))
                {
                    continue;
                }

                csprojPath = Path.GetFullPath(files[i]);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool IsIgnoredCsproj(string fileName)
    {
        for (int i = 0; i < s_ignoredCsprojFileNames.Length; i++)
        {
            if (fileName.Equals(s_ignoredCsprojFileNames[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void SortPathsDeterministically(string[] paths)
    {
        Array.Sort(paths, static (a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b));
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a, b);
        });
    }
}
