using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BringEditor.UI;
using BringEngine.Assets.Data;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using Hexa.NET.ImGui;

namespace BringEditor.Core;

public enum EditorSchemaTarget : byte
{
    Marker = 0,
    Asset = 1,
}

public enum EditorSchemaFieldType : byte
{
    Float = 0,
    Int = 1,
    Bool = 2,
    String = 3,
    Vec3 = 4,
    Color = 5,
    Enum = 6,
    Asset = 7,
    Object = 8,
    Array = 9,
}

public enum EditorSchemaGizmoShape : byte
{
    None = 0,
    WireSphere = 1,
    WireBox = 2,
    WireCone = 3,
    WireCircle = 4,
    Arrow = 5,
    Axis = 6,
}

public sealed class EditorSchemaGizmoDefinition
{
    public EditorSchemaGizmoShape Shape
    {
        get; init;
    }

    public ColorF Color { get; init; } = new ColorF(1.0f, 0.72f, 0.22f, 0.92f);

    public string RadiusProperty { get; init; } = string.Empty;

    public float Radius { get; init; } = 1.0f;

    public string ExtentsProperty { get; init; } = string.Empty;

    public Vec3 Extents { get; init; } = new Vec3(0.5f, 0.5f, 0.5f);

    public string AngleProperty { get; init; } = string.Empty;

    public float Angle { get; init; } = 30.0f;

    public string LengthProperty { get; init; } = string.Empty;

    public float Length { get; init; } = 2.0f;
}

public sealed class EditorSchemaFieldDefinition
{
    public string Key { get; init; } = string.Empty;

    public string Label { get; init; } = string.Empty;

    public EditorSchemaFieldType Type
    {
        get; init;
    }

    public string Tooltip { get; init; } = string.Empty;

    public string Section { get; init; } = string.Empty;

    public bool HasMin
    {
        get; init;
    }

    public float Min
    {
        get; init;
    }

    public bool HasMax
    {
        get; init;
    }

    public float Max
    {
        get; init;
    }

    public float Step { get; init; } = 0.05f;

    public float DefaultFloat
    {
        get; init;
    }

    public int DefaultInt
    {
        get; init;
    }

    public bool DefaultBool
    {
        get; init;
    }

    public string DefaultString { get; init; } = string.Empty;

    public Vec3 DefaultVec3
    {
        get; init;
    }

    public ColorF DefaultColor { get; init; } = ColorF.White;

    public string[] Choices { get; init; } = Array.Empty<string>();

    public string AssetFilter { get; init; } = string.Empty;

    public EditorSchemaFieldType ItemType { get; init; } = EditorSchemaFieldType.String;

    public IReadOnlyList<EditorSchemaFieldDefinition> Fields { get; init; } = Array.Empty<EditorSchemaFieldDefinition>();
}

public sealed class EditorSchemaDefinition
{
    public int SchemaVersion { get; init; } = 1;

    public string Id { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string SourcePath { get; init; } = string.Empty;

    public EditorSchemaTarget Target
    {
        get; init;
    }

    public string MarkerKind { get; init; } = string.Empty;

    public string[] Extensions { get; init; } = Array.Empty<string>();

    public string[] FileNames { get; init; } = Array.Empty<string>();

    public EditorSchemaGizmoDefinition? Gizmo
    {
        get; init;
    }

    public IReadOnlyList<EditorSchemaFieldDefinition> Fields { get; init; } = Array.Empty<EditorSchemaFieldDefinition>();
}

/// <summary>
/// Editable JSON document backed by an <see cref="EditorSchemaDefinition"/> with dirty tracking,
/// snapshot Undo/Redo, and crash-safe atomic disk writes.
/// </summary>
public sealed class CustomJsonAssetDocument
{
    private static readonly JsonDocumentOptions s_docOptions = new JsonDocumentOptions
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 64,
    };

    private static readonly JsonSerializerOptions s_indentedOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
    };

    private static readonly JsonSerializerOptions s_compactOptions = new JsonSerializerOptions
    {
        WriteIndented = false,
    };

    public EditorSchemaDefinition Schema
    {
        get; private set;
    }

    public JsonObject Root
    {
        get; private set;
    }

    public string? FilePath
    {
        get; private set;
    }

    public bool IsDirty
    {
        get; set;
    }

    public readonly EditorUndoStack Undo = new();

    public string DisplayName => !string.IsNullOrEmpty(FilePath)
        ? Path.GetFileName(FilePath)
        : (!string.IsNullOrWhiteSpace(Schema.Title) ? Schema.Title : "custom.json");

    public CustomJsonAssetDocument(EditorSchemaDefinition schema)
    {
        Schema = schema ?? throw new ArgumentNullException(nameof(schema));
        Root = CreateDefaultObject(schema.Fields);
        Undo.Reset(SerializeToUtf8(indented: false));
    }

    public bool TryLoadFromBytes(ReadOnlySpan<byte> utf8, EditorSchemaDefinition schema, out string error)
    {
        error = string.Empty;
        if (schema == null)
        {
            error = "Schema must not be null.";
            return false;
        }

        ReadOnlySpan<byte> clean = StripUtf8Bom(utf8);
        if (clean.IsEmpty)
        {
            error = "JSON document is empty.";
            return false;
        }

        try
        {
            JsonNode? parsed = JsonNode.Parse(clean, documentOptions: s_docOptions);
            if (parsed is not JsonObject obj)
            {
                error = "Custom JSON asset root must be a JSON object.";
                return false;
            }

            Schema = schema;
            Root = obj;
            IsDirty = false;
            Undo.Reset(SerializeToUtf8(indented: false));
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to parse JSON asset: {ex.Message}";
            return false;
        }
    }

    public bool TryLoadFromFile(string path, EditorSchemaDefinition schema, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"JSON asset file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (!TryLoadFromBytes(bytes, schema, out error))
            {
                return false;
            }

            FilePath = Path.GetFullPath(path);
            IsDirty = false;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to read JSON asset '{path}': {ex.Message}";
            return false;
        }
    }

    public byte[] SerializeToUtf8(bool indented = true)
    {
        string text = Root.ToJsonString(indented ? s_indentedOptions : s_compactOptions);
        return Encoding.UTF8.GetBytes(text);
    }

    public bool Save(out string error)
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            error = "No file path is set for this custom JSON asset.";
            return false;
        }

        return SaveAs(FilePath, out error);
    }

    public bool SaveAs(string path, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Target file path is empty.";
            return false;
        }

        try
        {
            string fullPath = Path.GetFullPath(path);
            byte[] bytes = SerializeToUtf8(indented: true);
            AtomicWriteAllBytes(fullPath, bytes);
            FilePath = fullPath;
            IsDirty = false;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to save JSON asset '{path}': {ex.Message}";
            return false;
        }
    }

    public void CommitUndo()
    {
        byte[] snap = SerializeToUtf8(indented: false);
        if (Undo.Push(snap))
        {
            IsDirty = true;
        }
    }

    public bool TryUndo()
    {
        if (!Undo.TryUndo(out byte[] snap))
        {
            return false;
        }

        return RestoreSnapshot(snap);
    }

    public bool TryRedo()
    {
        if (!Undo.TryRedo(out byte[] snap))
        {
            return false;
        }

        return RestoreSnapshot(snap);
    }

    public void ApplySchemaDefaults(bool overwriteExisting = false)
    {
        ApplyDefaultsRecursive(Root, Schema.Fields, overwriteExisting);
    }

    public static JsonObject CreateDefaultObject(IReadOnlyList<EditorSchemaFieldDefinition> fields)
    {
        var obj = new JsonObject();
        ApplyDefaultsRecursive(obj, fields, overwriteExisting: true);
        return obj;
    }

    public static JsonNode CreateDefaultNodeForField(EditorSchemaFieldDefinition field)
    {
        switch (field.Type)
        {
            case EditorSchemaFieldType.Float:
                return JsonValue.Create(field.DefaultFloat);

            case EditorSchemaFieldType.Int:
                return JsonValue.Create(field.DefaultInt);

            case EditorSchemaFieldType.Bool:
                return JsonValue.Create(field.DefaultBool);

            case EditorSchemaFieldType.Vec3:
                return new JsonArray
                {
                    JsonValue.Create(field.DefaultVec3.X),
                    JsonValue.Create(field.DefaultVec3.Y),
                    JsonValue.Create(field.DefaultVec3.Z),
                };

            case EditorSchemaFieldType.Color:
                return new JsonArray
                {
                    JsonValue.Create(field.DefaultColor.R),
                    JsonValue.Create(field.DefaultColor.G),
                    JsonValue.Create(field.DefaultColor.B),
                    JsonValue.Create(field.DefaultColor.A),
                };

            case EditorSchemaFieldType.Enum:
            {
                string def = !string.IsNullOrEmpty(field.DefaultString)
                    ? field.DefaultString
                    : (field.Choices.Length > 0 ? field.Choices[0] : string.Empty);
                return JsonValue.Create(def);
            }

            case EditorSchemaFieldType.Object:
                return CreateDefaultObject(field.Fields);

            case EditorSchemaFieldType.Array:
                return new JsonArray();

            default:
                return JsonValue.Create(field.DefaultString ?? string.Empty);
        }
    }

    public static JsonNode CreateDefaultArrayItemNode(EditorSchemaFieldDefinition arrayField)
    {
        switch (arrayField.ItemType)
        {
            case EditorSchemaFieldType.Float:
                return JsonValue.Create(arrayField.DefaultFloat);

            case EditorSchemaFieldType.Int:
                return JsonValue.Create(arrayField.DefaultInt);

            case EditorSchemaFieldType.Bool:
                return JsonValue.Create(arrayField.DefaultBool);

            case EditorSchemaFieldType.Vec3:
                return new JsonArray
                {
                    JsonValue.Create(arrayField.DefaultVec3.X),
                    JsonValue.Create(arrayField.DefaultVec3.Y),
                    JsonValue.Create(arrayField.DefaultVec3.Z),
                };

            case EditorSchemaFieldType.Color:
                return new JsonArray
                {
                    JsonValue.Create(arrayField.DefaultColor.R),
                    JsonValue.Create(arrayField.DefaultColor.G),
                    JsonValue.Create(arrayField.DefaultColor.B),
                    JsonValue.Create(arrayField.DefaultColor.A),
                };

            case EditorSchemaFieldType.Enum:
            {
                string def = !string.IsNullOrEmpty(arrayField.DefaultString)
                    ? arrayField.DefaultString
                    : (arrayField.Choices.Length > 0 ? arrayField.Choices[0] : string.Empty);
                return JsonValue.Create(def);
            }

            case EditorSchemaFieldType.Object:
                return CreateDefaultObject(arrayField.Fields);

            default:
                return JsonValue.Create(arrayField.DefaultString ?? string.Empty);
        }
    }

    private bool RestoreSnapshot(byte[] snap)
    {
        try
        {
            JsonNode? parsed = JsonNode.Parse(snap, documentOptions: s_docOptions);
            if (parsed is not JsonObject obj)
            {
                return false;
            }

            Root = obj;
            IsDirty = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyDefaultsRecursive(
        JsonObject target,
        IReadOnlyList<EditorSchemaFieldDefinition> fields,
        bool overwriteExisting)
    {
        for (int i = 0; i < fields.Count; i++)
        {
            EditorSchemaFieldDefinition field = fields[i];
            if (string.IsNullOrWhiteSpace(field.Key))
            {
                continue;
            }

            if (field.Type == EditorSchemaFieldType.Object)
            {
                if (!target.TryGetPropertyValue(field.Key, out JsonNode? existing) || existing is not JsonObject childObj || overwriteExisting)
                {
                    target[field.Key] = CreateDefaultObject(field.Fields);
                }
                else
                {
                    ApplyDefaultsRecursive(childObj, field.Fields, overwriteExisting: false);
                }

                continue;
            }

            if (overwriteExisting || !target.ContainsKey(field.Key))
            {
                target[field.Key] = CreateDefaultNodeForField(field);
            }
        }
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
        {
            return utf8.Slice(3);
        }

        return utf8;
    }

    internal static void AtomicWriteAllBytes(string fullPath, byte[] bytes)
    {
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tmpPath, bytes);
            File.Move(tmpPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch
                {
                }
            }
        }
    }
}

/// <summary>
/// Tier 1 declarative schema registry scanning <c>assets/editor/*.bschema.json</c> for game-defined
/// Level Marker inspectors + viewport gizmos and structured custom JSON asset inspectors.
/// </summary>
public sealed unsafe class EditorSchemaRegistry
{
    public const string SchemaExtension = ".bschema.json";

    private static readonly JsonDocumentOptions s_jsonOptions = new JsonDocumentOptions
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 64,
    };

    private readonly List<EditorSchemaDefinition> _schemas = new();
    private readonly List<EditorSchemaDefinition> _markerSchemas = new();
    private readonly List<EditorSchemaDefinition> _assetSchemas = new();
    private readonly Dictionary<string, EditorSchemaDefinition> _markersByKind = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _supportedAssetExtensions = new();
    private readonly List<string> _supportedAssetFileNames = new();
    private readonly List<string> _loadErrors = new();
    private readonly List<AssetPickerOption> _assetPickerScratch = new(32);

    private string _loadedProjectRoot = string.Empty;
    private int _revision;

    public int SchemaCount => _schemas.Count;

    public int Revision => _revision;

    public string LoadedProjectRoot => _loadedProjectRoot;

    public IReadOnlyList<EditorSchemaDefinition> Schemas => _schemas;

    public IReadOnlyList<EditorSchemaDefinition> MarkerSchemas => _markerSchemas;

    public IReadOnlyList<EditorSchemaDefinition> AssetSchemas => _assetSchemas;

    public IReadOnlyList<string> LoadErrors => _loadErrors;

    public void Clear()
    {
        _schemas.Clear();
        _markerSchemas.Clear();
        _assetSchemas.Clear();
        _markersByKind.Clear();
        _supportedAssetExtensions.Clear();
        _supportedAssetFileNames.Clear();
        _loadErrors.Clear();
        _loadedProjectRoot = string.Empty;
        _revision++;
    }

    public int Reload(string? projectRoot, EditorConsoleLog? console = null)
    {
        _schemas.Clear();
        _markerSchemas.Clear();
        _assetSchemas.Clear();
        _markersByKind.Clear();
        _supportedAssetExtensions.Clear();
        _supportedAssetFileNames.Clear();
        _loadErrors.Clear();
        _loadedProjectRoot = string.IsNullOrWhiteSpace(projectRoot) ? string.Empty : Path.GetFullPath(projectRoot);
        _revision++;

        if (string.IsNullOrEmpty(_loadedProjectRoot))
        {
            return 0;
        }

        string editorSchemaDir = Path.Combine(_loadedProjectRoot, "assets", "editor");
        if (!Directory.Exists(editorSchemaDir))
        {
            return 0;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(editorSchemaDir, "*" + SchemaExtension, SearchOption.AllDirectories);
        }
        catch (Exception ex)
        {
            string err = $"Failed to scan schema directory '{editorSchemaDir}': {ex.Message}";
            _loadErrors.Add(err);
            console?.Warn(err);
            return 0;
        }

        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        var extSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < files.Length; i++)
        {
            string file = files[i];
            try
            {
                byte[] bytes = File.ReadAllBytes(file);
                if (!TryParseSchemaBytes(bytes, file, out EditorSchemaDefinition? schema, out string parseError) || schema == null)
                {
                    string msg = $"Invalid schema '{Path.GetFileName(file)}': {parseError}";
                    _loadErrors.Add(msg);
                    console?.Warn(msg);
                    continue;
                }

                RegisterSchemaInternal(schema, extSet, fileNameSet, console);
            }
            catch (Exception ex)
            {
                string msg = $"Failed to load schema '{file}': {ex.Message}";
                _loadErrors.Add(msg);
                console?.Warn(msg);
            }
        }

        if (_schemas.Count > 0)
        {
            console?.Info($"Loaded {_schemas.Count} editor schema(s) ({_markerSchemas.Count} marker, {_assetSchemas.Count} asset) from assets/editor/.");
        }

        return _schemas.Count;
    }

    public bool TryLoadSchemaFromBytes(
        ReadOnlySpan<byte> utf8,
        string sourcePath,
        out EditorSchemaDefinition? schema,
        out string error)
    {
        return TryParseSchemaBytes(utf8, sourcePath, out schema, out error);
    }

    public bool TryHandleWatchedFileChanged(string? changedPath, string? projectRoot, EditorConsoleLog? console = null)
    {
        if (!IsSchemaFilePath(changedPath))
        {
            return false;
        }

        string effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : _loadedProjectRoot;
        if (string.IsNullOrWhiteSpace(effectiveRoot))
        {
            return false;
        }

        Reload(effectiveRoot, console);
        return true;
    }

    public static bool IsSchemaFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return path.Trim().EndsWith(SchemaExtension, StringComparison.OrdinalIgnoreCase);
    }

    public bool HasMarkerSchema(string? markerKind)
    {
        if (string.IsNullOrWhiteSpace(markerKind))
        {
            return false;
        }

        return _markersByKind.ContainsKey(markerKind.Trim());
    }

    public bool TryGetMarkerSchema(string? markerKind, out EditorSchemaDefinition? schema)
    {
        if (string.IsNullOrWhiteSpace(markerKind))
        {
            schema = null;
            return false;
        }

        return _markersByKind.TryGetValue(markerKind.Trim(), out schema);
    }

    public IReadOnlyList<string> GetSupportedAssetExtensions()
    {
        return _supportedAssetExtensions;
    }

    public IReadOnlyList<string> GetSupportedAssetFileNames()
    {
        return _supportedAssetFileNames;
    }

    public bool TryFindAssetSchema(string? filePathOrName, out EditorSchemaDefinition? schema)
    {
        schema = null;
        if (string.IsNullOrWhiteSpace(filePathOrName) || _assetSchemas.Count == 0)
        {
            return false;
        }

        string fileName = Path.GetFileName(filePathOrName.Trim());
        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        // 1. Exact fileName match takes precedence
        for (int i = 0; i < _assetSchemas.Count; i++)
        {
            EditorSchemaDefinition candidate = _assetSchemas[i];
            for (int f = 0; f < candidate.FileNames.Length; f++)
            {
                if (fileName.Equals(candidate.FileNames[f], StringComparison.OrdinalIgnoreCase))
                {
                    schema = candidate;
                    return true;
                }
            }
        }

        // 2. Longest matching extension suffix (e.g. ".wave.json" beats ".json")
        EditorSchemaDefinition? best = null;
        int bestLen = -1;
        for (int i = 0; i < _assetSchemas.Count; i++)
        {
            EditorSchemaDefinition candidate = _assetSchemas[i];
            for (int e = 0; e < candidate.Extensions.Length; e++)
            {
                string ext = candidate.Extensions[e];
                if (ext.Length > bestLen && fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    best = candidate;
                    bestLen = ext.Length;
                }
            }
        }

        if (best != null)
        {
            schema = best;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Populates missing (or all, when <paramref name="overwriteExisting"/> is true) marker properties
    /// according to the matching marker schema's field defaults.
    /// </summary>
    public bool ApplyMarkerSchemaDefaults(LevelDocument doc, int markerIndex, bool overwriteExisting = false)
    {
        if (doc == null || (uint)markerIndex >= (uint)doc.Markers.Count)
        {
            return false;
        }

        LevelMarkerData marker = doc.Markers[markerIndex];
        if (!TryGetMarkerSchema(marker.KindText.ToString(), out EditorSchemaDefinition? schema) || schema == null)
        {
            return false;
        }

        bool changed = false;
        for (int i = 0; i < schema.Fields.Count; i++)
        {
            EditorSchemaFieldDefinition field = schema.Fields[i];
            if (string.IsNullOrWhiteSpace(field.Key))
            {
                continue;
            }

            int existingLocal = FindMarkerPropertyIndex(doc, markerIndex, field.Key);
            if (existingLocal >= 0 && !overwriteExisting)
            {
                continue;
            }

            LevelPropertyData prop = CreateDefaultMarkerProperty(field);
            if (existingLocal >= 0)
            {
                LevelMarkerData currentMk = doc.Markers[markerIndex];
                doc.Properties[currentMk.PropertyStart + existingLocal] = prop;
            }
            else
            {
                doc.AddMarkerProperty(markerIndex, prop);
            }

            changed = true;
        }

        if (changed)
        {
            doc.IsDirty = true;
        }

        return changed;
    }

    public bool TryDrawMarkerInspector(
        LevelDocument doc,
        int markerIndex,
        IReadOnlyList<ProjectAssetItem>? projectAssets = null,
        EditorConsoleLog? console = null)
    {
        bool drew = TryDrawMarkerInspector(doc, markerIndex, out bool modified, out bool commitUndo, projectAssets, console);
        if (drew && commitUndo)
        {
            doc.CommitUndo();
        }
        else if (drew && modified)
        {
            doc.IsDirty = true;
        }

        return drew;
    }

    public bool TryDrawMarkerInspector(
        LevelDocument doc,
        int markerIndex,
        out bool modified,
        out bool commitUndo,
        IReadOnlyList<ProjectAssetItem>? projectAssets = null,
        EditorConsoleLog? console = null)
    {
        modified = false;
        commitUndo = false;

        if (doc == null || (uint)markerIndex >= (uint)doc.Markers.Count)
        {
            return false;
        }

        LevelMarkerData marker = doc.Markers[markerIndex];
        string kindText = marker.KindText.Length > 0 ? marker.KindText.ToString() : string.Empty;
        if (!TryGetMarkerSchema(kindText, out EditorSchemaDefinition? schema) || schema == null)
        {
            return false;
        }

        string sectionTitle = string.IsNullOrWhiteSpace(schema.Title) ? $"{kindText} Schema" : schema.Title;
        if (EditorUi.BeginSectionWithAction(
            $"MarkerSchema_{schema.Id}",
            sectionTitle,
            EditorIcons.WandSparkles,
            EditorIcons.RotateCcw,
            "Reset schema fields to default values",
            out bool resetClicked,
            defaultOpen: true))
        {
            if (resetClicked)
            {
                if (ApplyMarkerSchemaDefaults(doc, markerIndex, overwriteExisting: true))
                {
                    modified = true;
                    commitUndo = true;
                    console?.Info($"Reset marker '{marker.Name}' properties to '{sectionTitle}' defaults.");
                }
            }

            if (!string.IsNullOrWhiteSpace(schema.Description))
            {
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextMuted);
                ImGui.TextWrapped(schema.Description);
                ImGui.PopStyleColor();
                ImGui.Dummy(new Vector2(0f, 3f));
            }

            if (EditorUi.BeginPropertyGrid($"MarkerSchemaGrid_{schema.Id}", 118f))
            {
                for (int i = 0; i < schema.Fields.Count; i++)
                {
                    EditorSchemaFieldDefinition field = schema.Fields[i];
                    if (string.IsNullOrWhiteSpace(field.Key))
                    {
                        continue;
                    }

                    ImGui.PushID(i);
                    try
                    {
                        bool fieldChanged = DrawMarkerSchemaField(doc, markerIndex, field, projectAssets, out bool fieldCommitted);
                        if (fieldChanged)
                        {
                            modified = true;
                            doc.IsDirty = true;
                        }

                        if (fieldCommitted)
                        {
                            commitUndo = true;
                        }
                    }
                    finally
                    {
                        ImGui.PopID();
                    }
                }

                EditorUi.EndPropertyGrid();
            }

            EditorUi.EndSection();
        }

        return true;
    }

    public void DrawMarkerGizmos(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        LevelDocument doc,
        int selectedMarkerIndex = -1)
    {
        if (draw.Handle == null || doc == null || _markersByKind.Count == 0)
        {
            return;
        }

        for (int i = 0; i < doc.Markers.Count; i++)
        {
            LevelMarkerData marker = doc.Markers[i];
            DrawMarkerGizmo(draw, in viewProj, vpMin, vpSize, in marker, doc.Properties, selected: i == selectedMarkerIndex);
        }
    }

    public void DrawMarkerGizmo(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        in LevelMarkerData marker,
        IReadOnlyList<LevelPropertyData> allProperties,
        bool selected)
    {
        if (draw.Handle == null || marker.KindText.Length <= 0)
        {
            return;
        }

        if (!TryGetMarkerSchema(marker.KindText.ToString(), out EditorSchemaDefinition? schema) ||
            schema == null ||
            schema.Gizmo == null ||
            schema.Gizmo.Shape == EditorSchemaGizmoShape.None)
        {
            return;
        }

        EditorSchemaGizmoDefinition gizmo = schema.Gizmo;
        ColorF baseColor = gizmo.Color;
        if (selected)
        {
            baseColor = new ColorF(
                MathF.Min(1f, baseColor.R * 1.18f + 0.08f),
                MathF.Min(1f, baseColor.G * 1.18f + 0.08f),
                MathF.Min(1f, baseColor.B * 1.18f + 0.08f),
                MathF.Min(1f, MathF.Max(baseColor.A, 0.96f)));
        }

        uint colU32 = PackColor(baseColor);
        float thickness = selected ? 2.1f : 1.4f;
        Quat rot = LevelDataSystem.EulerDegToQuat(marker.RotationEulerDeg);

        switch (gizmo.Shape)
        {
            case EditorSchemaGizmoShape.WireSphere:
            {
                float radius = ResolveMarkerFloatProperty(in marker, allProperties, gizmo.RadiusProperty, gizmo.Radius);
                radius = MathF.Max(0.05f, radius);
                ViewportGizmos.DrawWireSphere(draw, in viewProj, vpMin, vpSize, marker.Position, radius, colU32, thickness);
                break;
            }

            case EditorSchemaGizmoShape.WireBox:
            {
                Vec3 extents = ResolveMarkerVec3Property(in marker, allProperties, gizmo.ExtentsProperty, gizmo.Extents);
                extents = new Vec3(
                    MathF.Max(0.05f, MathF.Abs(extents.X)),
                    MathF.Max(0.05f, MathF.Abs(extents.Y)),
                    MathF.Max(0.05f, MathF.Abs(extents.Z)));
                ViewportGizmos.DrawWireBox(draw, in viewProj, vpMin, vpSize, marker.Position, extents, rot, colU32, thickness);
                break;
            }

            case EditorSchemaGizmoShape.WireCircle:
            {
                float radius = ResolveMarkerFloatProperty(in marker, allProperties, gizmo.RadiusProperty, gizmo.Radius);
                radius = MathF.Max(0.05f, radius);
                Vec3 axisU = rot.Rotate(Vec3.UnitX);
                Vec3 axisV = rot.Rotate(Vec3.UnitZ);
                ViewportGizmos.DrawWireCircle(draw, in viewProj, vpMin, vpSize, marker.Position, axisU, axisV, radius, colU32, thickness);
                break;
            }

            case EditorSchemaGizmoShape.WireCone:
            {
                float angleDeg = Math.Clamp(ResolveMarkerFloatProperty(in marker, allProperties, gizmo.AngleProperty, gizmo.Angle), 1f, 85f);
                float length = MathF.Max(0.1f, ResolveMarkerFloatProperty(in marker, allProperties, gizmo.LengthProperty, gizmo.Length));
                Vec3 fwd = rot.Rotate(Vec3.Forward);
                if (fwd.LengthSq() < 1e-6f)
                {
                    fwd = Vec3.Forward;
                }
                else
                {
                    fwd = fwd.Normalized();
                }

                Vec3 refAxis = DetMath.Abs(fwd.Y) < 0.9f ? Vec3.Up : Vec3.Right;
                Vec3 u = Vec3.Cross(fwd, refAxis).Normalized();
                Vec3 v = Vec3.Cross(fwd, u).Normalized();
                float baseRadius = DetMath.Tan(angleDeg * DetMath.Deg2Rad) * length;
                Vec3 baseCenter = marker.Position + fwd * length;

                ViewportGizmos.DrawWireCircle(draw, in viewProj, vpMin, vpSize, baseCenter, u, v, baseRadius, colU32, thickness, 20);
                ViewportGizmos.DrawLine3D(draw, in viewProj, vpMin, vpSize, marker.Position, baseCenter + u * baseRadius, colU32, thickness);
                ViewportGizmos.DrawLine3D(draw, in viewProj, vpMin, vpSize, marker.Position, baseCenter - u * baseRadius, colU32, thickness);
                ViewportGizmos.DrawLine3D(draw, in viewProj, vpMin, vpSize, marker.Position, baseCenter + v * baseRadius, colU32, thickness);
                ViewportGizmos.DrawLine3D(draw, in viewProj, vpMin, vpSize, marker.Position, baseCenter - v * baseRadius, colU32, thickness);
                break;
            }

            case EditorSchemaGizmoShape.Arrow:
            {
                float length = MathF.Max(0.1f, ResolveMarkerFloatProperty(in marker, allProperties, gizmo.LengthProperty, gizmo.Length));
                Vec3 dir = rot.Rotate(Vec3.Forward);
                if (dir.LengthSq() < 1e-6f)
                {
                    dir = Vec3.Forward;
                }
                else
                {
                    dir = dir.Normalized();
                }

                Vec3 end = marker.Position + dir * length;
                DrawArrow3D(draw, in viewProj, vpMin, vpSize, marker.Position, end, colU32, thickness);
                break;
            }

            case EditorSchemaGizmoShape.Axis:
            {
                float length = MathF.Max(0.15f, ResolveMarkerFloatProperty(in marker, allProperties, gizmo.LengthProperty, gizmo.Length));
                DrawArrow3D(draw, in viewProj, vpMin, vpSize, marker.Position, marker.Position + rot.Rotate(Vec3.UnitX) * length, ImGuiFieldHelpers.PackRgba(238, 78, 78, 240), thickness);
                DrawArrow3D(draw, in viewProj, vpMin, vpSize, marker.Position, marker.Position + rot.Rotate(Vec3.UnitY) * length, ImGuiFieldHelpers.PackRgba(82, 224, 110, 240), thickness);
                DrawArrow3D(draw, in viewProj, vpMin, vpSize, marker.Position, marker.Position + rot.Rotate(Vec3.UnitZ) * length, ImGuiFieldHelpers.PackRgba(80, 155, 248, 240), thickness);
                break;
            }
        }
    }

    public bool DrawCustomJsonAssetInspector(
        CustomJsonAssetDocument document,
        IReadOnlyList<ProjectAssetItem>? projectAssets = null,
        EditorConsoleLog? console = null)
    {
        return DrawCustomJsonAssetInspector(document, out _, projectAssets, console);
    }

    public bool DrawCustomJsonAssetInspector(
        CustomJsonAssetDocument document,
        out bool saved,
        IReadOnlyList<ProjectAssetItem>? projectAssets = null,
        EditorConsoleLog? console = null)
    {
        saved = false;
        if (document == null)
        {
            return false;
        }

        EditorSchemaDefinition schema = document.Schema;
        string title = string.IsNullOrWhiteSpace(schema.Title) ? document.DisplayName : schema.Title;
        string badge = document.IsDirty ? "Modified" : "JSON Schema";
        Vector4 badgeColor = document.IsDirty ? EditorTheme.Warning : EditorTheme.AccentPrimary;
        EditorUi.DrawInspectorHeader(EditorIcons.FileJson, EditorTheme.AccentBright, title, badge, badgeColor, document.DisplayName);

        float toolbarH = MathF.Round(22f * EditorTheme.ActiveScale);
        if (EditorUi.ToolbarButton(
            "JsonSave",
            EditorIcons.Save,
            "Save",
            "Save JSON asset atomically",
            enabled: !string.IsNullOrWhiteSpace(document.FilePath),
            height: toolbarH))
        {
            if (document.Save(out string saveErr))
            {
                saved = true;
                console?.Info($"Saved '{document.DisplayName}'.");
            }
            else
            {
                console?.Error(saveErr);
            }
        }

        ImGui.SameLine(0f, 4f);
        if (EditorUi.ToolbarButton("JsonUndo", EditorIcons.Undo, null, "Undo JSON edit", enabled: document.Undo.CanUndo, height: toolbarH))
        {
            document.TryUndo();
        }

        ImGui.SameLine(0f, 4f);
        if (EditorUi.ToolbarButton("JsonRedo", EditorIcons.Redo, null, "Redo JSON edit", enabled: document.Undo.CanRedo, height: toolbarH))
        {
            document.TryRedo();
        }

        ImGui.SameLine(0f, 4f);
        if (EditorUi.ToolbarButton("JsonDefaults", EditorIcons.RotateCcw, "Fill Defaults", "Populate missing schema default keys", height: toolbarH))
        {
            document.ApplySchemaDefaults(overwriteExisting: false);
            document.CommitUndo();
        }

        ImGui.Dummy(new Vector2(0f, 4f));

        if (!string.IsNullOrWhiteSpace(schema.Description))
        {
            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextMuted);
            ImGui.TextWrapped(schema.Description);
            ImGui.PopStyleColor();
            ImGui.Dummy(new Vector2(0f, 4f));
        }

        bool modified = false;
        bool commitUndo = false;
        DrawJsonObjectFields(
            $"JsonRoot_{schema.Id}",
            document.Root,
            schema.Fields,
            projectAssets,
            ref modified,
            ref commitUndo);

        if (commitUndo)
        {
            document.CommitUndo();
        }
        else if (modified)
        {
            document.IsDirty = true;
        }

        return modified || commitUndo;
    }

    public static string FormatVec3(Vec3 value)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{value.X:0.####}, {value.Y:0.####}, {value.Z:0.####}");
    }

    public static bool TryParseVec3(string? text, out Vec3 value)
    {
        value = Vec3.Zero;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string cleaned = text.Trim().Trim('[', ']', '(', ')');
        string[] parts = cleaned.Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            return false;
        }

        if (float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
            float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) &&
            float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z) &&
            float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z))
        {
            value = new Vec3(x, y, z);
            return true;
        }

        return false;
    }

    public static string FormatColor(ColorF value)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{value.R:0.####}, {value.G:0.####}, {value.B:0.####}, {value.A:0.####}");
    }

    public static bool TryParseColor(string? text, out ColorF value)
    {
        value = ColorF.White;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string trimmed = text.Trim();
        if (trimmed[0] == '#')
        {
            return TryParseHexColor(trimmed, out value);
        }

        string cleaned = trimmed.Trim('[', ']', '(', ')');
        string[] parts = cleaned.Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            return false;
        }

        if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r) ||
            !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float g) ||
            !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float b))
        {
            return false;
        }

        float a = 1f;
        if (parts.Length >= 4 && !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out a))
        {
            return false;
        }

        if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b) || !float.IsFinite(a))
        {
            return false;
        }

        value = new ColorF(r, g, b, a);
        return true;
    }

    private void RegisterSchemaInternal(
        EditorSchemaDefinition schema,
        HashSet<string> extSet,
        HashSet<string> fileNameSet,
        EditorConsoleLog? console)
    {
        _schemas.Add(schema);

        if (schema.Target == EditorSchemaTarget.Marker)
        {
            if (_markersByKind.ContainsKey(schema.MarkerKind))
            {
                console?.Warn($"Duplicate marker schema for markerKind '{schema.MarkerKind}' in '{schema.SourcePath}'; overriding previous entry.");
            }

            _markersByKind[schema.MarkerKind] = schema;
            _markerSchemas.Add(schema);
        }
        else
        {
            _assetSchemas.Add(schema);
            for (int i = 0; i < schema.Extensions.Length; i++)
            {
                if (extSet.Add(schema.Extensions[i]))
                {
                    _supportedAssetExtensions.Add(schema.Extensions[i]);
                }
            }

            for (int i = 0; i < schema.FileNames.Length; i++)
            {
                if (fileNameSet.Add(schema.FileNames[i]))
                {
                    _supportedAssetFileNames.Add(schema.FileNames[i]);
                }
            }
        }
    }

    private bool DrawMarkerSchemaField(
        LevelDocument doc,
        int markerIndex,
        EditorSchemaFieldDefinition field,
        IReadOnlyList<ProjectAssetItem>? projectAssets,
        out bool committed)
    {
        committed = false;
        string label = string.IsNullOrWhiteSpace(field.Label) ? field.Key : field.Label;
        string? tooltip = string.IsNullOrWhiteSpace(field.Tooltip) ? null : field.Tooltip;
        int localIdx = FindMarkerPropertyIndex(doc, markerIndex, field.Key);
        bool hasProp = localIdx >= 0;
        LevelPropertyData existing = hasProp
            ? doc.Properties[doc.Markers[markerIndex].PropertyStart + localIdx]
            : default;

        switch (field.Type)
        {
            case EditorSchemaFieldType.Float:
            {
                float val = hasProp ? ReadFloatFromProperty(in existing, field.DefaultFloat) : field.DefaultFloat;
                bool changed = field.HasMin && field.HasMax
                    ? EditorUi.PropertySliderFloat(label, ref val, field.Min, field.Max, out committed, "%.3f", tooltip)
                    : EditorUi.PropertyFloat(label, ref val, out committed, field.Step > 0f ? field.Step : 0.05f, 0f, 0f, "%.3f", tooltip);
                if (changed)
                {
                    val = ClampSchemaFloat(val, field);
                    SetMarkerProperty(doc, markerIndex, localIdx, new LevelPropertyData
                    {
                        Key = StringId.Hash(field.Key),
                        KeyText = FixedString64.From(field.Key),
                        Kind = LevelPropertyKind.Float,
                        FloatValue = val,
                    });
                    return true;
                }

                return false;
            }

            case EditorSchemaFieldType.Int:
            {
                int val = hasProp ? ReadIntFromProperty(in existing, field.DefaultInt) : field.DefaultInt;
                bool changed = field.HasMin && field.HasMax
                    ? EditorUi.PropertySliderInt(label, ref val, (int)MathF.Round(field.Min), (int)MathF.Round(field.Max), out committed, "%d", tooltip)
                    : EditorUi.PropertyDragInt(label, ref val, out committed, field.Step > 0f ? field.Step : 1f, 0, 0, tooltip);
                if (changed)
                {
                    val = ClampSchemaInt(val, field);
                    SetMarkerProperty(doc, markerIndex, localIdx, new LevelPropertyData
                    {
                        Key = StringId.Hash(field.Key),
                        KeyText = FixedString64.From(field.Key),
                        Kind = LevelPropertyKind.Int,
                        IntValue = val,
                        FloatValue = val,
                    });
                    return true;
                }

                return false;
            }

            case EditorSchemaFieldType.Bool:
            {
                bool val = hasProp ? ReadBoolFromProperty(in existing, field.DefaultBool) : field.DefaultBool;
                if (EditorUi.PropertyBool(label, ref val, tooltip))
                {
                    committed = true;
                    SetMarkerProperty(doc, markerIndex, localIdx, new LevelPropertyData
                    {
                        Key = StringId.Hash(field.Key),
                        KeyText = FixedString64.From(field.Key),
                        Kind = LevelPropertyKind.Bool,
                        IntValue = val ? 1 : 0,
                        FloatValue = val ? 1f : 0f,
                    });
                    return true;
                }

                return false;
            }

            case EditorSchemaFieldType.Vec3:
            {
                Vec3 val = field.DefaultVec3;
                if (hasProp && existing.Kind == LevelPropertyKind.String && TryParseVec3(existing.StringValue.ToString(), out Vec3 parsed))
                {
                    val = parsed;
                }

                if (EditorUi.PropertyVec3(label, ref val, out committed, field.Step > 0f ? field.Step : 0.05f, 0f, field.HasMin ? field.Min : 0f, field.HasMax ? field.Max : 0f, "%.2f", tooltip))
                {
                    SetMarkerProperty(doc, markerIndex, localIdx, new LevelPropertyData
                    {
                        Key = StringId.Hash(field.Key),
                        KeyText = FixedString64.From(field.Key),
                        Kind = LevelPropertyKind.String,
                        StringValue = FixedString256.From(FormatVec3(val)),
                    });
                    return true;
                }

                return false;
            }

            case EditorSchemaFieldType.Color:
            {
                ColorF val = field.DefaultColor;
                if (hasProp && existing.Kind == LevelPropertyKind.String && TryParseColor(existing.StringValue.ToString(), out ColorF parsed))
                {
                    val = parsed;
                }

                if (EditorUi.PropertyColor4(label, ref val, out committed, tooltip))
                {
                    SetMarkerProperty(doc, markerIndex, localIdx, new LevelPropertyData
                    {
                        Key = StringId.Hash(field.Key),
                        KeyText = FixedString64.From(field.Key),
                        Kind = LevelPropertyKind.String,
                        StringValue = FixedString256.From(FormatColor(val)),
                    });
                    return true;
                }

                return false;
            }

            case EditorSchemaFieldType.Enum:
            {
                string currentStr = hasProp && existing.Kind == LevelPropertyKind.String
                    ? existing.StringValue.ToString()
                    : field.DefaultString;
                string[] choices = field.Choices;
                if (choices.Length == 0)
                {
                    if (EditorUi.PropertyText(label, ref currentStr, 250u, out committed, tooltip))
                    {
                        SetMarkerProperty(doc, markerIndex, localIdx, CreateStringProperty(field.Key, currentStr));
                        return true;
                    }

                    return false;
                }

                int selected = 0;
                for (int c = 0; c < choices.Length; c++)
                {
                    if (string.Equals(choices[c], currentStr, StringComparison.OrdinalIgnoreCase))
                    {
                        selected = c;
                        break;
                    }
                }

                if (EditorUi.PropertyCombo(label, ref selected, choices, tooltip))
                {
                    committed = true;
                    string chosen = (uint)selected < (uint)choices.Length ? choices[selected] : string.Empty;
                    SetMarkerProperty(doc, markerIndex, localIdx, CreateStringProperty(field.Key, chosen));
                    return true;
                }

                return false;
            }

            case EditorSchemaFieldType.Asset:
            {
                string currentStr = hasProp && existing.Kind == LevelPropertyKind.String
                    ? existing.StringValue.ToString()
                    : field.DefaultString;
                if (projectAssets != null && projectAssets.Count > 0)
                {
                    BuildFilteredAssetPickerOptions(projectAssets, field.AssetFilter, _assetPickerScratch);
                    AssetPickerResult pick = EditorUi.AssetPickerCombo(
                        $"mk_asset_{field.Key}",
                        label,
                        currentStr,
                        _assetPickerScratch,
                        rowTooltip: tooltip);
                    if (pick.Changed)
                    {
                        committed = true;
                        SetMarkerProperty(doc, markerIndex, localIdx, CreateStringProperty(field.Key, pick.NewValue));
                        return true;
                    }

                    return false;
                }

                if (EditorUi.PropertyText(label, ref currentStr, 250u, out committed, tooltip))
                {
                    SetMarkerProperty(doc, markerIndex, localIdx, CreateStringProperty(field.Key, currentStr));
                    return true;
                }

                return false;
            }

            default:
            {
                string currentStr = hasProp && existing.Kind == LevelPropertyKind.String
                    ? existing.StringValue.ToString()
                    : field.DefaultString;
                if (EditorUi.PropertyText(label, ref currentStr, 250u, out committed, tooltip))
                {
                    SetMarkerProperty(doc, markerIndex, localIdx, CreateStringProperty(field.Key, currentStr));
                    return true;
                }

                return false;
            }
        }
    }

    private void DrawJsonObjectFields(
        string gridId,
        JsonObject target,
        IReadOnlyList<EditorSchemaFieldDefinition> fields,
        IReadOnlyList<ProjectAssetItem>? projectAssets,
        ref bool modified,
        ref bool commitUndo)
    {
        bool gridOpen = false;
        int gridChunk = 0;

        for (int i = 0; i < fields.Count; i++)
        {
            EditorSchemaFieldDefinition field = fields[i];
            if (string.IsNullOrWhiteSpace(field.Key))
            {
                continue;
            }

            if (field.Type == EditorSchemaFieldType.Object || field.Type == EditorSchemaFieldType.Array)
            {
                if (gridOpen)
                {
                    EditorUi.EndPropertyGrid();
                    gridOpen = false;
                }

                ImGui.PushID(i);
                try
                {
                    if (field.Type == EditorSchemaFieldType.Object)
                    {
                        DrawJsonNestedObject(target, field, projectAssets, ref modified, ref commitUndo);
                    }
                    else
                    {
                        DrawJsonArrayField(target, field, projectAssets, ref modified, ref commitUndo);
                    }
                }
                finally
                {
                    ImGui.PopID();
                }
            }
            else
            {
                if (!gridOpen)
                {
                    gridOpen = EditorUi.BeginPropertyGrid($"{gridId}_{gridChunk++}", 118f);
                }

                if (gridOpen)
                {
                    ImGui.PushID(i);
                    try
                    {
                        DrawJsonScalarPropertyRow(target, field, projectAssets, ref modified, ref commitUndo);
                    }
                    finally
                    {
                        ImGui.PopID();
                    }
                }
            }
        }

        if (gridOpen)
        {
            EditorUi.EndPropertyGrid();
        }
    }

    private void DrawJsonNestedObject(
        JsonObject parent,
        EditorSchemaFieldDefinition field,
        IReadOnlyList<ProjectAssetItem>? projectAssets,
        ref bool modified,
        ref bool commitUndo)
    {
        string title = string.IsNullOrWhiteSpace(field.Label) ? field.Key : field.Label;
        if (!EditorUi.BeginSection($"JsonObj_{field.Key}", EditorIcons.Boxes, title, defaultOpen: true))
        {
            return;
        }

        bool attached = parent.TryGetPropertyValue(field.Key, out JsonNode? node) && node is JsonObject;
        JsonObject childObj = attached ? (JsonObject)node! : CustomJsonAssetDocument.CreateDefaultObject(field.Fields);

        bool childModified = false;
        bool childCommitUndo = false;
        ImGui.Indent(8f);
        DrawJsonObjectFields($"Obj_{field.Key}", childObj, field.Fields, projectAssets, ref childModified, ref childCommitUndo);
        ImGui.Unindent(8f);
        EditorUi.EndSection();

        if (childModified || childCommitUndo)
        {
            if (!attached)
            {
                parent[field.Key] = childObj;
            }

            modified |= childModified;
            commitUndo |= childCommitUndo;
        }
    }

    private void DrawJsonArrayField(
        JsonObject parent,
        EditorSchemaFieldDefinition field,
        IReadOnlyList<ProjectAssetItem>? projectAssets,
        ref bool modified,
        ref bool commitUndo)
    {
        bool attached = parent.TryGetPropertyValue(field.Key, out JsonNode? node) && node is JsonArray;
        JsonArray? arr = attached ? (JsonArray)node! : null;
        int count = arr != null ? arr.Count : 0;

        string title = $"{(string.IsNullOrWhiteSpace(field.Label) ? field.Key : field.Label)} ({count})";
        if (!EditorUi.BeginSectionWithAction(
            $"JsonArr_{field.Key}",
            title,
            EditorIcons.List,
            EditorIcons.Plus,
            "Add element",
            out bool addClicked,
            defaultOpen: true))
        {
            return;
        }

        if (addClicked)
        {
            if (arr == null)
            {
                arr = new JsonArray();
                parent[field.Key] = arr;
            }

            arr.Add(CustomJsonAssetDocument.CreateDefaultArrayItemNode(field));
            modified = true;
            commitUndo = true;
        }

        if (arr == null)
        {
            EditorUi.EndSection();
            return;
        }

        int removeIndex = -1;
        int moveUpIndex = -1;
        int moveDownIndex = -1;

        for (int idx = 0; idx < arr.Count; idx++)
        {
            ImGui.PushID(idx);
            try
            {
                if (field.ItemType == EditorSchemaFieldType.Object)
                {
                    if (arr[idx] is not JsonObject elemObj)
                    {
                        elemObj = CustomJsonAssetDocument.CreateDefaultObject(field.Fields);
                        arr[idx] = elemObj;
                        modified = true;
                    }

                    string elemTitle = $"Element [{idx}]";
                    if (EditorUi.BeginSectionWithAction(
                        $"ArrElem_{field.Key}_{idx}",
                        elemTitle,
                        EditorIcons.Box,
                        EditorIcons.Trash,
                        "Remove element",
                        out bool delClicked,
                        defaultOpen: true))
                    {
                        if (delClicked)
                        {
                            removeIndex = idx;
                        }
                        else
                        {
                            ImGui.Indent(8f);
                            DrawJsonObjectFields($"ArrObj_{field.Key}_{idx}", elemObj, field.Fields, projectAssets, ref modified, ref commitUndo);
                            ImGui.Unindent(8f);
                        }

                        EditorUi.EndSection();
                    }
                    else if (delClicked)
                    {
                        removeIndex = idx;
                    }
                }
                else
                {
                    if (EditorUi.BeginPropertyGrid($"ArrPrim_{field.Key}_{idx}", 64f))
                    {
                        DrawJsonArrayPrimitiveElement(arr, idx, field, projectAssets, ref modified, ref commitUndo, out bool reqDel, out bool reqUp, out bool reqDown);
                        if (reqDel)
                        {
                            removeIndex = idx;
                        }
                        else if (reqUp)
                        {
                            moveUpIndex = idx;
                        }
                        else if (reqDown)
                        {
                            moveDownIndex = idx;
                        }

                        EditorUi.EndPropertyGrid();
                    }
                }
            }
            finally
            {
                ImGui.PopID();
            }
        }

        if (removeIndex >= 0 && removeIndex < arr.Count)
        {
            arr.RemoveAt(removeIndex);
            modified = true;
            commitUndo = true;
        }
        else if (moveUpIndex > 0 && moveUpIndex < arr.Count)
        {
            JsonNode? moved = arr[moveUpIndex]?.DeepClone();
            arr.RemoveAt(moveUpIndex);
            arr.Insert(moveUpIndex - 1, moved);
            modified = true;
            commitUndo = true;
        }
        else if (moveDownIndex >= 0 && moveDownIndex + 1 < arr.Count)
        {
            JsonNode? moved = arr[moveDownIndex]?.DeepClone();
            arr.RemoveAt(moveDownIndex);
            arr.Insert(moveDownIndex + 1, moved);
            modified = true;
            commitUndo = true;
        }

        EditorUi.EndSection();
    }

    private void DrawJsonArrayPrimitiveElement(
        JsonArray arr,
        int idx,
        EditorSchemaFieldDefinition field,
        IReadOnlyList<ProjectAssetItem>? projectAssets,
        ref bool modified,
        ref bool commitUndo,
        out bool removeRequested,
        out bool moveUpRequested,
        out bool moveDownRequested)
    {
        removeRequested = false;
        moveUpRequested = false;
        moveDownRequested = false;

        EditorUi.PropertyRow($"[{idx}]");
        float btnH = ImGui.GetFrameHeight();
        float buttonsW = btnH * 3f + 8f;
        float editW = MathF.Max(60f, ImGui.GetContentRegionAvail().X - buttonsW);
        ImGui.SetNextItemWidth(editW);

        JsonNode? currentNode = arr[idx];
        bool changed = false;
        bool committed = false;

        switch (field.ItemType)
        {
            case EditorSchemaFieldType.Float:
            {
                float val = ReadNodeFloat(currentNode, field.DefaultFloat);
                float dragMin = field.HasMin && field.HasMax ? field.Min : 0f;
                float dragMax = field.HasMin && field.HasMax ? field.Max : 0f;
                if (EditorUi.NumericDragFloat("##v", ref val, out committed, field.Step > 0f ? field.Step : 0.05f, dragMin, dragMax))
                {
                    val = ClampSchemaFloat(val, field);
                    arr[idx] = JsonValue.Create(val);
                    changed = true;
                }

                break;
            }

            case EditorSchemaFieldType.Int:
            {
                int val = ReadNodeInt(currentNode, field.DefaultInt);
                int dragMin = field.HasMin && field.HasMax ? (int)MathF.Round(field.Min) : 0;
                int dragMax = field.HasMin && field.HasMax ? (int)MathF.Round(field.Max) : 0;
                if (EditorUi.NumericDragInt("##v", ref val, out committed, field.Step > 0f ? field.Step : 1f, dragMin, dragMax))
                {
                    val = ClampSchemaInt(val, field);
                    arr[idx] = JsonValue.Create(val);
                    changed = true;
                }

                break;
            }

            case EditorSchemaFieldType.Bool:
            {
                bool val = ReadNodeBool(currentNode, field.DefaultBool);
                if (ImGui.Checkbox("##v", ref val))
                {
                    arr[idx] = JsonValue.Create(val);
                    changed = true;
                    committed = true;
                }

                break;
            }

            case EditorSchemaFieldType.Vec3:
            {
                Vec3 val = ReadNodeVec3(currentNode, field.DefaultVec3);
                if (ImGuiFieldHelpers.DragVec3("##v", ref val, field.Step > 0f ? field.Step : 0.05f, field.HasMin ? field.Min : 0f, field.HasMax ? field.Max : 0f))
                {
                    arr[idx] = new JsonArray { JsonValue.Create(val.X), JsonValue.Create(val.Y), JsonValue.Create(val.Z) };
                    changed = true;
                }

                committed = ImGui.IsItemDeactivatedAfterEdit();
                break;
            }

            case EditorSchemaFieldType.Color:
            {
                ColorF val = ReadNodeColor(currentNode, field.DefaultColor);
                if (ImGuiFieldHelpers.EditColor4("##v", ref val))
                {
                    arr[idx] = new JsonArray { JsonValue.Create(val.R), JsonValue.Create(val.G), JsonValue.Create(val.B), JsonValue.Create(val.A) };
                    changed = true;
                }

                committed = ImGui.IsItemDeactivatedAfterEdit();
                break;
            }

            case EditorSchemaFieldType.Enum:
            {
                string s = ReadNodeString(currentNode, field.DefaultString);
                if (field.Choices.Length > 0)
                {
                    int cur = 0;
                    for (int c = 0; c < field.Choices.Length; c++)
                    {
                        if (string.Equals(field.Choices[c], s, StringComparison.OrdinalIgnoreCase))
                        {
                            cur = c;
                            break;
                        }
                    }

                    if (ImGui.Combo("##v", ref cur, field.Choices, field.Choices.Length))
                    {
                        arr[idx] = JsonValue.Create((uint)cur < (uint)field.Choices.Length ? field.Choices[cur] : string.Empty);
                        changed = true;
                        committed = true;
                    }
                }
                else
                {
                    if (ImGui.InputText("##v", ref s, 256u))
                    {
                        arr[idx] = JsonValue.Create(s);
                        changed = true;
                    }

                    committed = ImGui.IsItemDeactivatedAfterEdit();
                }

                break;
            }

            default:
            {
                string s = ReadNodeString(currentNode, field.DefaultString);
                if (field.ItemType == EditorSchemaFieldType.Asset && projectAssets != null && projectAssets.Count > 0)
                {
                    BuildFilteredAssetPickerOptions(projectAssets, field.AssetFilter, _assetPickerScratch);
                    if (ImGui.BeginCombo("##v", string.IsNullOrEmpty(s) ? "(None)" : s))
                    {
                        for (int a = 0; a < _assetPickerScratch.Count; a++)
                        {
                            bool sel = string.Equals(_assetPickerScratch[a].Value, s, StringComparison.OrdinalIgnoreCase);
                            if (ImGui.Selectable(_assetPickerScratch[a].DisplayLabel, sel))
                            {
                                arr[idx] = JsonValue.Create(_assetPickerScratch[a].Value);
                                changed = true;
                                committed = true;
                            }
                        }

                        ImGui.EndCombo();
                    }
                }
                else
                {
                    if (ImGui.InputText("##v", ref s, 256u))
                    {
                        arr[idx] = JsonValue.Create(s);
                        changed = true;
                    }

                    committed = ImGui.IsItemDeactivatedAfterEdit();
                }

                break;
            }
        }

        if (changed)
        {
            modified = true;
        }

        if (committed)
        {
            commitUndo = true;
        }

        ImGui.SameLine(0f, 3f);
        if (EditorUi.ToolbarButton("Up", EditorIcons.ArrowUp, null, "Move up", enabled: idx > 0, height: btnH))
        {
            moveUpRequested = true;
        }

        ImGui.SameLine(0f, 2f);
        if (EditorUi.ToolbarButton("Dn", EditorIcons.ArrowDown, null, "Move down", enabled: idx + 1 < arr.Count, height: btnH))
        {
            moveDownRequested = true;
        }

        ImGui.SameLine(0f, 2f);
        if (EditorUi.ToolbarButton("Del", EditorIcons.Close, null, "Remove item", height: btnH))
        {
            removeRequested = true;
        }
    }

    private void DrawJsonScalarPropertyRow(
        JsonObject target,
        EditorSchemaFieldDefinition field,
        IReadOnlyList<ProjectAssetItem>? projectAssets,
        ref bool modified,
        ref bool commitUndo)
    {
        string label = string.IsNullOrWhiteSpace(field.Label) ? field.Key : field.Label;
        string? tooltip = string.IsNullOrWhiteSpace(field.Tooltip) ? null : field.Tooltip;
        target.TryGetPropertyValue(field.Key, out JsonNode? currentNode);

        switch (field.Type)
        {
            case EditorSchemaFieldType.Float:
            {
                float val = ReadNodeFloat(currentNode, field.DefaultFloat);
                bool changed = field.HasMin && field.HasMax
                    ? EditorUi.PropertySliderFloat(label, ref val, field.Min, field.Max, out bool committed, "%.3f", tooltip)
                    : EditorUi.PropertyFloat(label, ref val, out committed, field.Step > 0f ? field.Step : 0.05f, 0f, 0f, "%.3f", tooltip);
                if (changed)
                {
                    val = ClampSchemaFloat(val, field);
                    target[field.Key] = JsonValue.Create(val);
                    modified = true;
                }

                if (committed)
                {
                    commitUndo = true;
                }

                break;
            }

            case EditorSchemaFieldType.Int:
            {
                int val = ReadNodeInt(currentNode, field.DefaultInt);
                bool changed = field.HasMin && field.HasMax
                    ? EditorUi.PropertySliderInt(label, ref val, (int)MathF.Round(field.Min), (int)MathF.Round(field.Max), out bool committed, "%d", tooltip)
                    : EditorUi.PropertyDragInt(label, ref val, out committed, field.Step > 0f ? field.Step : 1f, 0, 0, tooltip);
                if (changed)
                {
                    val = ClampSchemaInt(val, field);
                    target[field.Key] = JsonValue.Create(val);
                    modified = true;
                }

                if (committed)
                {
                    commitUndo = true;
                }

                break;
            }

            case EditorSchemaFieldType.Bool:
            {
                bool val = ReadNodeBool(currentNode, field.DefaultBool);
                if (EditorUi.PropertyBool(label, ref val, tooltip))
                {
                    target[field.Key] = JsonValue.Create(val);
                    modified = true;
                    commitUndo = true;
                }

                break;
            }

            case EditorSchemaFieldType.Vec3:
            {
                Vec3 val = ReadNodeVec3(currentNode, field.DefaultVec3);
                if (EditorUi.PropertyVec3(label, ref val, out bool committed, field.Step > 0f ? field.Step : 0.05f, 0f, field.HasMin ? field.Min : 0f, field.HasMax ? field.Max : 0f, "%.2f", tooltip))
                {
                    target[field.Key] = new JsonArray
                    {
                        JsonValue.Create(val.X),
                        JsonValue.Create(val.Y),
                        JsonValue.Create(val.Z),
                    };
                    modified = true;
                }

                if (committed)
                {
                    commitUndo = true;
                }

                break;
            }

            case EditorSchemaFieldType.Color:
            {
                ColorF val = ReadNodeColor(currentNode, field.DefaultColor);
                if (EditorUi.PropertyColor4(label, ref val, out bool committed, tooltip))
                {
                    target[field.Key] = new JsonArray
                    {
                        JsonValue.Create(val.R),
                        JsonValue.Create(val.G),
                        JsonValue.Create(val.B),
                        JsonValue.Create(val.A),
                    };
                    modified = true;
                }

                if (committed)
                {
                    commitUndo = true;
                }

                break;
            }

            case EditorSchemaFieldType.Enum:
            {
                string val = ReadNodeString(currentNode, field.DefaultString);
                if (field.Choices.Length == 0)
                {
                    if (EditorUi.PropertyText(label, ref val, 256u, out bool committed, tooltip))
                    {
                        target[field.Key] = JsonValue.Create(val);
                        modified = true;
                    }

                    if (committed)
                    {
                        commitUndo = true;
                    }

                    break;
                }

                int selected = 0;
                for (int c = 0; c < field.Choices.Length; c++)
                {
                    if (string.Equals(field.Choices[c], val, StringComparison.OrdinalIgnoreCase))
                    {
                        selected = c;
                        break;
                    }
                }

                if (EditorUi.PropertyCombo(label, ref selected, field.Choices, tooltip))
                {
                    string chosen = (uint)selected < (uint)field.Choices.Length ? field.Choices[selected] : string.Empty;
                    target[field.Key] = JsonValue.Create(chosen);
                    modified = true;
                    commitUndo = true;
                }

                break;
            }

            case EditorSchemaFieldType.Asset:
            {
                string val = ReadNodeString(currentNode, field.DefaultString);
                if (projectAssets != null && projectAssets.Count > 0)
                {
                    BuildFilteredAssetPickerOptions(projectAssets, field.AssetFilter, _assetPickerScratch);
                    AssetPickerResult pick = EditorUi.AssetPickerCombo(
                        $"json_asset_{field.Key}",
                        label,
                        val,
                        _assetPickerScratch,
                        rowTooltip: tooltip);
                    if (pick.Changed)
                    {
                        target[field.Key] = JsonValue.Create(pick.NewValue);
                        modified = true;
                        commitUndo = true;
                    }
                }
                else
                {
                    if (EditorUi.PropertyText(label, ref val, 256u, out bool committed, tooltip))
                    {
                        target[field.Key] = JsonValue.Create(val);
                        modified = true;
                    }

                    if (committed)
                    {
                        commitUndo = true;
                    }
                }

                break;
            }

            default:
            {
                string val = ReadNodeString(currentNode, field.DefaultString);
                if (EditorUi.PropertyText(label, ref val, 512u, out bool committed, tooltip))
                {
                    target[field.Key] = JsonValue.Create(val);
                    modified = true;
                }

                if (committed)
                {
                    commitUndo = true;
                }

                break;
            }
        }
    }

    private static bool TryParseSchemaBytes(
        ReadOnlySpan<byte> utf8,
        string sourcePath,
        out EditorSchemaDefinition? schema,
        out string error)
    {
        schema = null;
        error = string.Empty;

        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
        {
            utf8 = utf8.Slice(3);
        }

        if (utf8.IsEmpty)
        {
            error = "Schema file is empty.";
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(utf8.ToArray(), s_jsonOptions);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Schema JSON root must be an object.";
                return false;
            }

            int schemaVersion = 1;
            if (root.TryGetProperty("schemaVersion", out JsonElement verElem) && verElem.ValueKind == JsonValueKind.Number && verElem.TryGetInt32(out int v))
            {
                if (v < 1)
                {
                    error = "schemaVersion must be >= 1.";
                    return false;
                }

                schemaVersion = v;
            }

            if (!TryGetStringProperty(root, "target", out string targetStr) || string.IsNullOrWhiteSpace(targetStr))
            {
                error = "Schema is missing required 'target' ('marker' or 'asset').";
                return false;
            }

            EditorSchemaTarget target;
            if (targetStr.Equals("marker", StringComparison.OrdinalIgnoreCase))
            {
                target = EditorSchemaTarget.Marker;
            }
            else if (targetStr.Equals("asset", StringComparison.OrdinalIgnoreCase))
            {
                target = EditorSchemaTarget.Asset;
            }
            else
            {
                error = $"Unknown schema target '{targetStr}' (expected 'marker' or 'asset').";
                return false;
            }

            string id = TryGetStringProperty(root, "id", out string rawId) && !string.IsNullOrWhiteSpace(rawId)
                ? rawId.Trim()
                : Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(sourcePath));
            string title = TryGetStringProperty(root, "title", out string rawTitle) && !string.IsNullOrWhiteSpace(rawTitle)
                ? rawTitle.Trim()
                : id;
            string description = TryGetStringProperty(root, "description", out string rawDesc) ? rawDesc.Trim() : string.Empty;

            string markerKind = string.Empty;
            string[] extensions = Array.Empty<string>();
            string[] fileNames = Array.Empty<string>();
            EditorSchemaGizmoDefinition? gizmo = null;

            if (target == EditorSchemaTarget.Marker)
            {
                if (!TryGetStringProperty(root, "markerKind", out string rawMarkerKind) || string.IsNullOrWhiteSpace(rawMarkerKind))
                {
                    error = "Marker schema is missing required non-empty 'markerKind'.";
                    return false;
                }

                markerKind = rawMarkerKind.Trim();
                if (root.TryGetProperty("gizmo", out JsonElement gizmoElem) && gizmoElem.ValueKind == JsonValueKind.Object)
                {
                    if (!TryParseGizmo(gizmoElem, out gizmo, out error))
                    {
                        return false;
                    }
                }
            }
            else
            {
                extensions = ReadStringArrayNormalized(root, "extensions", ensureLeadingDot: true);
                fileNames = ReadStringArrayNormalized(root, "fileNames", ensureLeadingDot: false);
                if (extensions.Length == 0 && fileNames.Length == 0)
                {
                    error = "Asset schema must declare at least one entry in 'extensions' or 'fileNames'.";
                    return false;
                }
            }

            var fields = new List<EditorSchemaFieldDefinition>();
            if (root.TryGetProperty("fields", out JsonElement fieldsElem))
            {
                if (fieldsElem.ValueKind != JsonValueKind.Array)
                {
                    error = "'fields' must be a JSON array.";
                    return false;
                }

                if (!TryParseFieldsArray(fieldsElem, fields, out error))
                {
                    return false;
                }
            }

            schema = new EditorSchemaDefinition
            {
                SchemaVersion = schemaVersion,
                Id = string.IsNullOrWhiteSpace(id) ? "schema" : id,
                Title = string.IsNullOrWhiteSpace(title) ? "Schema" : title,
                Description = description,
                SourcePath = sourcePath ?? string.Empty,
                Target = target,
                MarkerKind = markerKind,
                Extensions = extensions,
                FileNames = fileNames,
                Gizmo = gizmo,
                Fields = fields.ToArray(),
            };
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryParseGizmo(JsonElement elem, out EditorSchemaGizmoDefinition? gizmo, out string error)
    {
        gizmo = null;
        error = string.Empty;

        EditorSchemaGizmoShape shape = EditorSchemaGizmoShape.WireSphere;
        if (TryGetStringProperty(elem, "shape", out string shapeStr) && !string.IsNullOrWhiteSpace(shapeStr))
        {
            if (!TryParseGizmoShape(shapeStr, out shape))
            {
                error = $"Unknown gizmo shape '{shapeStr}' (expected WireSphere, WireBox, WireCone, WireCircle, Arrow, or Axis).";
                return false;
            }
        }

        ColorF color = new ColorF(1.0f, 0.72f, 0.22f, 0.92f);
        if (elem.TryGetProperty("color", out JsonElement colElem) && TryReadColorElement(colElem, out ColorF parsedColor))
        {
            color = parsedColor;
        }

        float radius = TryGetFloatProperty(elem, "radius", out float parsedRadius) ? parsedRadius : 1.0f;
        Vec3 extents = elem.TryGetProperty("extents", out JsonElement extElem) && TryReadVec3Element(extElem, out Vec3 parsedExt)
            ? parsedExt
            : new Vec3(0.5f, 0.5f, 0.5f);
        float angle = TryGetFloatProperty(elem, "angle", out float parsedAngle) ? parsedAngle : 30.0f;
        float length = TryGetFloatProperty(elem, "length", out float parsedLen) ? parsedLen : 2.0f;

        gizmo = new EditorSchemaGizmoDefinition
        {
            Shape = shape,
            Color = color,
            RadiusProperty = TryGetStringProperty(elem, "radiusProperty", out string rp) ? rp.Trim() : string.Empty,
            Radius = radius,
            ExtentsProperty = TryGetStringProperty(elem, "extentsProperty", out string ep) ? ep.Trim() : string.Empty,
            Extents = extents,
            AngleProperty = TryGetStringProperty(elem, "angleProperty", out string ap) ? ap.Trim() : string.Empty,
            Angle = angle,
            LengthProperty = TryGetStringProperty(elem, "lengthProperty", out string lp) ? lp.Trim() : string.Empty,
            Length = length,
        };
        return true;
    }

    private static bool TryParseFieldsArray(JsonElement arr, List<EditorSchemaFieldDefinition> output, out string error)
    {
        error = string.Empty;
        int index = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                error = $"Field at index {index} must be a JSON object.";
                return false;
            }

            if (!TryParseField(item, out EditorSchemaFieldDefinition? field, out error) || field == null)
            {
                error = $"Field[{index}]: {error}";
                return false;
            }

            output.Add(field);
            index++;
        }

        return true;
    }

    private static bool TryParseField(JsonElement elem, out EditorSchemaFieldDefinition? field, out string error)
    {
        field = null;
        error = string.Empty;

        string key = TryGetStringProperty(elem, "key", out string k) && !string.IsNullOrWhiteSpace(k)
            ? k.Trim()
            : (TryGetStringProperty(elem, "name", out string n) ? n.Trim() : string.Empty);
        if (string.IsNullOrWhiteSpace(key))
        {
            error = "Field is missing required non-empty 'key'.";
            return false;
        }

        string typeStr = TryGetStringProperty(elem, "type", out string t) && !string.IsNullOrWhiteSpace(t)
            ? t.Trim()
            : "string";
        if (!TryParseFieldType(typeStr, out EditorSchemaFieldType fieldType))
        {
            error = $"Unknown field type '{typeStr}' on field '{key}'.";
            return false;
        }

        string label = TryGetStringProperty(elem, "label", out string lbl) && !string.IsNullOrWhiteSpace(lbl)
            ? lbl.Trim()
            : key;
        string tooltip = TryGetStringProperty(elem, "tooltip", out string tip) ? tip.Trim() : string.Empty;
        string section = TryGetStringProperty(elem, "section", out string sec) ? sec.Trim() : string.Empty;
        bool hasMin = TryGetFloatProperty(elem, "min", out float minVal);
        bool hasMax = TryGetFloatProperty(elem, "max", out float maxVal);
        if (hasMin && hasMax && minVal > maxVal)
        {
            (minVal, maxVal) = (maxVal, minVal);
        }
        float step = TryGetFloatProperty(elem, "step", out float stepVal) && stepVal > 0f
            ? stepVal
            : (fieldType == EditorSchemaFieldType.Int ? 1f : 0.05f);

        string[] choices = ReadStringArrayNormalized(elem, "choices", ensureLeadingDot: false);
        if (choices.Length == 0)
        {
            choices = ReadStringArrayNormalized(elem, "enumValues", ensureLeadingDot: false);
        }

        string assetFilter = TryGetStringProperty(elem, "assetFilter", out string af)
            ? af.Trim()
            : (TryGetStringProperty(elem, "filter", out string flt) ? flt.Trim() : string.Empty);

        float defFloat = 0f;
        int defInt = 0;
        bool defBool = false;
        string defString = string.Empty;
        Vec3 defVec3 = Vec3.Zero;
        ColorF defColor = ColorF.White;

        if (elem.TryGetProperty("default", out JsonElement defElem))
        {
            if (defElem.ValueKind == JsonValueKind.Number)
            {
                if (defElem.TryGetSingle(out float f) && float.IsFinite(f))
                {
                    defFloat = f;
                }

                if (defElem.TryGetInt32(out int iv))
                {
                    defInt = iv;
                }
                else
                {
                    defInt = (int)MathF.Round(defFloat);
                }
            }
            else if (defElem.ValueKind == JsonValueKind.True)
            {
                defBool = true;
                defInt = 1;
                defFloat = 1f;
            }
            else if (defElem.ValueKind == JsonValueKind.False)
            {
                defBool = false;
                defInt = 0;
                defFloat = 0f;
            }
            else if (defElem.ValueKind == JsonValueKind.String)
            {
                defString = defElem.GetString() ?? string.Empty;
                if (fieldType == EditorSchemaFieldType.Color && TryParseColor(defString, out ColorF parsedCol))
                {
                    defColor = parsedCol;
                }
                else if (fieldType == EditorSchemaFieldType.Vec3 && TryParseVec3(defString, out Vec3 parsedVec))
                {
                    defVec3 = parsedVec;
                }
            }
            else if (defElem.ValueKind == JsonValueKind.Array || defElem.ValueKind == JsonValueKind.Object)
            {
                if (fieldType == EditorSchemaFieldType.Vec3 && TryReadVec3Element(defElem, out Vec3 parsedVec))
                {
                    defVec3 = parsedVec;
                }
                else if (fieldType == EditorSchemaFieldType.Color && TryReadColorElement(defElem, out ColorF parsedCol))
                {
                    defColor = parsedCol;
                }
            }
        }

        if (fieldType == EditorSchemaFieldType.Enum && string.IsNullOrEmpty(defString) && choices.Length > 0)
        {
            defString = choices[0];
        }

        var nestedFields = new List<EditorSchemaFieldDefinition>();
        EditorSchemaFieldType itemType = EditorSchemaFieldType.String;

        if (fieldType == EditorSchemaFieldType.Object)
        {
            if (elem.TryGetProperty("fields", out JsonElement subFields) && subFields.ValueKind == JsonValueKind.Array)
            {
                if (!TryParseFieldsArray(subFields, nestedFields, out error))
                {
                    return false;
                }
            }
        }
        else if (fieldType == EditorSchemaFieldType.Array)
        {
            bool hasItemFields = false;
            if (elem.TryGetProperty("itemFields", out JsonElement itemFieldsElem) && itemFieldsElem.ValueKind == JsonValueKind.Array)
            {
                hasItemFields = true;
                if (!TryParseFieldsArray(itemFieldsElem, nestedFields, out error))
                {
                    return false;
                }
            }
            else if (elem.TryGetProperty("fields", out JsonElement altFieldsElem) && altFieldsElem.ValueKind == JsonValueKind.Array)
            {
                hasItemFields = true;
                if (!TryParseFieldsArray(altFieldsElem, nestedFields, out error))
                {
                    return false;
                }
            }

            if (TryGetStringProperty(elem, "itemType", out string itemTypeStr) && !string.IsNullOrWhiteSpace(itemTypeStr))
            {
                if (!TryParseFieldType(itemTypeStr.Trim(), out itemType))
                {
                    error = $"Unknown array itemType '{itemTypeStr}' on field '{key}'.";
                    return false;
                }
            }
            else
            {
                itemType = hasItemFields ? EditorSchemaFieldType.Object : EditorSchemaFieldType.String;
            }
        }

        field = new EditorSchemaFieldDefinition
        {
            Key = key,
            Label = label,
            Type = fieldType,
            Tooltip = tooltip,
            Section = section,
            HasMin = hasMin,
            Min = minVal,
            HasMax = hasMax,
            Max = maxVal,
            Step = step,
            DefaultFloat = defFloat,
            DefaultInt = defInt,
            DefaultBool = defBool,
            DefaultString = defString,
            DefaultVec3 = defVec3,
            DefaultColor = defColor,
            Choices = choices,
            AssetFilter = assetFilter,
            ItemType = itemType,
            Fields = nestedFields.ToArray(),
        };
        return true;
    }

    private static bool TryParseFieldType(string text, out EditorSchemaFieldType type)
    {
        switch (text.ToLowerInvariant())
        {
            case "float":
            case "number":
            case "single":
                type = EditorSchemaFieldType.Float;
                return true;

            case "int":
            case "int32":
            case "integer":
                type = EditorSchemaFieldType.Int;
                return true;

            case "bool":
            case "boolean":
                type = EditorSchemaFieldType.Bool;
                return true;

            case "string":
            case "text":
                type = EditorSchemaFieldType.String;
                return true;

            case "vec3":
            case "vector3":
                type = EditorSchemaFieldType.Vec3;
                return true;

            case "color":
            case "color4":
            case "rgba":
                type = EditorSchemaFieldType.Color;
                return true;

            case "enum":
            case "choice":
                type = EditorSchemaFieldType.Enum;
                return true;

            case "asset":
            case "path":
                type = EditorSchemaFieldType.Asset;
                return true;

            case "object":
            case "struct":
                type = EditorSchemaFieldType.Object;
                return true;

            case "array":
            case "list":
                type = EditorSchemaFieldType.Array;
                return true;

            default:
                type = default;
                return false;
        }
    }

    private static bool TryParseGizmoShape(string text, out EditorSchemaGizmoShape shape)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "none":
                shape = EditorSchemaGizmoShape.None;
                return true;

            case "wiresphere":
            case "sphere":
                shape = EditorSchemaGizmoShape.WireSphere;
                return true;

            case "wirebox":
            case "box":
                shape = EditorSchemaGizmoShape.WireBox;
                return true;

            case "wirecone":
            case "cone":
                shape = EditorSchemaGizmoShape.WireCone;
                return true;

            case "wirecircle":
            case "wirecirclexz":
            case "circle":
                shape = EditorSchemaGizmoShape.WireCircle;
                return true;

            case "arrow":
                shape = EditorSchemaGizmoShape.Arrow;
                return true;

            case "axis":
            case "axes":
                shape = EditorSchemaGizmoShape.Axis;
                return true;

            default:
                shape = EditorSchemaGizmoShape.None;
                return false;
        }
    }

    private static LevelPropertyData CreateDefaultMarkerProperty(EditorSchemaFieldDefinition field)
    {
        switch (field.Type)
        {
            case EditorSchemaFieldType.Float:
                return new LevelPropertyData
                {
                    Key = StringId.Hash(field.Key),
                    KeyText = FixedString64.From(field.Key),
                    Kind = LevelPropertyKind.Float,
                    FloatValue = field.DefaultFloat,
                };

            case EditorSchemaFieldType.Int:
                return new LevelPropertyData
                {
                    Key = StringId.Hash(field.Key),
                    KeyText = FixedString64.From(field.Key),
                    Kind = LevelPropertyKind.Int,
                    IntValue = field.DefaultInt,
                    FloatValue = field.DefaultInt,
                };

            case EditorSchemaFieldType.Bool:
                return new LevelPropertyData
                {
                    Key = StringId.Hash(field.Key),
                    KeyText = FixedString64.From(field.Key),
                    Kind = LevelPropertyKind.Bool,
                    IntValue = field.DefaultBool ? 1 : 0,
                    FloatValue = field.DefaultBool ? 1f : 0f,
                };

            case EditorSchemaFieldType.Vec3:
                return CreateStringProperty(field.Key, FormatVec3(field.DefaultVec3));

            case EditorSchemaFieldType.Color:
                return CreateStringProperty(field.Key, FormatColor(field.DefaultColor));

            default:
                return CreateStringProperty(field.Key, field.DefaultString);
        }
    }

    private static LevelPropertyData CreateStringProperty(string key, string value)
    {
        return new LevelPropertyData
        {
            Key = StringId.Hash(key),
            KeyText = FixedString64.From(key),
            Kind = LevelPropertyKind.String,
            StringValue = FixedString256.From(value ?? string.Empty),
        };
    }

    private static int FindMarkerPropertyIndex(LevelDocument doc, int markerIndex, string key)
    {
        LevelMarkerData mk = doc.Markers[markerIndex];
        StringId hash = StringId.Hash(key);
        for (int p = 0; p < mk.PropertyCount; p++)
        {
            int abs = mk.PropertyStart + p;
            if ((uint)abs >= (uint)doc.Properties.Count)
            {
                break;
            }

            LevelPropertyData prop = doc.Properties[abs];
            if (prop.KeyText.Length > 0)
            {
                if (string.Equals(prop.KeyText.ToString(), key, StringComparison.Ordinal))
                {
                    return p;
                }
            }
            else if (prop.Key == hash)
            {
                return p;
            }
        }

        return -1;
    }

    private static void SetMarkerProperty(LevelDocument doc, int markerIndex, int localIndex, LevelPropertyData prop)
    {
        if (localIndex >= 0)
        {
            int abs = doc.Markers[markerIndex].PropertyStart + localIndex;
            if ((uint)abs < (uint)doc.Properties.Count)
            {
                doc.Properties[abs] = prop;
                return;
            }
        }

        doc.AddMarkerProperty(markerIndex, prop);
    }

    private static float ReadFloatFromProperty(in LevelPropertyData prop, float fallback)
    {
        if (prop.Kind == LevelPropertyKind.Float && float.IsFinite(prop.FloatValue))
        {
            return prop.FloatValue;
        }

        if (prop.Kind == LevelPropertyKind.Int || prop.Kind == LevelPropertyKind.Bool)
        {
            return prop.IntValue;
        }

        return fallback;
    }

    private static int ReadIntFromProperty(in LevelPropertyData prop, int fallback)
    {
        if (prop.Kind == LevelPropertyKind.Int || prop.Kind == LevelPropertyKind.Bool)
        {
            return prop.IntValue;
        }

        if (prop.Kind == LevelPropertyKind.Float && float.IsFinite(prop.FloatValue))
        {
            return (int)MathF.Round(prop.FloatValue);
        }

        return fallback;
    }

    private static bool ReadBoolFromProperty(in LevelPropertyData prop, bool fallback)
    {
        if (prop.Kind == LevelPropertyKind.Bool || prop.Kind == LevelPropertyKind.Int)
        {
            return prop.IntValue != 0;
        }

        if (prop.Kind == LevelPropertyKind.Float)
        {
            return prop.FloatValue != 0f;
        }

        return fallback;
    }

    private static float ResolveMarkerFloatProperty(
        in LevelMarkerData marker,
        IReadOnlyList<LevelPropertyData> allProperties,
        string propertyKey,
        float fallback)
    {
        if (string.IsNullOrWhiteSpace(propertyKey) || marker.PropertyCount <= 0)
        {
            return fallback;
        }

        StringId hash = StringId.Hash(propertyKey);
        for (int p = 0; p < marker.PropertyCount; p++)
        {
            int abs = marker.PropertyStart + p;
            if ((uint)abs >= (uint)allProperties.Count)
            {
                break;
            }

            LevelPropertyData prop = allProperties[abs];
            bool match = prop.KeyText.Length > 0
                ? string.Equals(prop.KeyText.ToString(), propertyKey, StringComparison.Ordinal)
                : prop.Key == hash;
            if (match)
            {
                return ReadFloatFromProperty(in prop, fallback);
            }
        }

        return fallback;
    }

    private static Vec3 ResolveMarkerVec3Property(
        in LevelMarkerData marker,
        IReadOnlyList<LevelPropertyData> allProperties,
        string propertyKey,
        Vec3 fallback)
    {
        if (string.IsNullOrWhiteSpace(propertyKey) || marker.PropertyCount <= 0)
        {
            return fallback;
        }

        StringId hash = StringId.Hash(propertyKey);
        for (int p = 0; p < marker.PropertyCount; p++)
        {
            int abs = marker.PropertyStart + p;
            if ((uint)abs >= (uint)allProperties.Count)
            {
                break;
            }

            LevelPropertyData prop = allProperties[abs];
            bool match = prop.KeyText.Length > 0
                ? string.Equals(prop.KeyText.ToString(), propertyKey, StringComparison.Ordinal)
                : prop.Key == hash;
            if (!match)
            {
                continue;
            }

            if (prop.Kind == LevelPropertyKind.String && TryParseVec3(prop.StringValue.ToString(), out Vec3 vec))
            {
                return vec;
            }

            if (prop.Kind == LevelPropertyKind.Float && float.IsFinite(prop.FloatValue))
            {
                return new Vec3(prop.FloatValue, prop.FloatValue, prop.FloatValue);
            }

            if (prop.Kind == LevelPropertyKind.Int)
            {
                return new Vec3(prop.IntValue, prop.IntValue, prop.IntValue);
            }
        }

        return fallback;
    }

    private static void DrawArrow3D(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 start,
        Vec3 end,
        uint color,
        float thickness)
    {
        Vec3 delta = end - start;
        float len = delta.Length();
        if (!float.IsFinite(len) || len <= 1e-4f)
        {
            return;
        }

        ViewportGizmos.DrawLine3D(draw, in viewProj, vpMin, vpSize, start, end, color, thickness);

        Vec3 dir = delta / len;
        Vec3 refAxis = DetMath.Abs(dir.Y) < 0.9f ? Vec3.Up : Vec3.Right;
        Vec3 sideA = Vec3.Cross(dir, refAxis).Normalized();
        Vec3 sideB = Vec3.Cross(dir, sideA).Normalized();

        float headLen = Math.Clamp(len * 0.22f, 0.08f, 0.45f);
        float wing = headLen * 0.42f;
        Vec3 headBase = end - dir * headLen;

        ViewportGizmos.DrawLine3D(draw, in viewProj, vpMin, vpSize, end, headBase + sideA * wing, color, thickness);
        ViewportGizmos.DrawLine3D(draw, in viewProj, vpMin, vpSize, end, headBase - sideA * wing, color, thickness);
        ViewportGizmos.DrawLine3D(draw, in viewProj, vpMin, vpSize, end, headBase + sideB * wing, color, thickness);
        ViewportGizmos.DrawLine3D(draw, in viewProj, vpMin, vpSize, end, headBase - sideB * wing, color, thickness);
    }

    private static void BuildFilteredAssetPickerOptions(
        IReadOnlyList<ProjectAssetItem> assets,
        string filter,
        List<AssetPickerOption> destination)
    {
        destination.Clear();
        string[] tokens = string.IsNullOrWhiteSpace(filter)
            ? Array.Empty<string>()
            : filter.Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        for (int i = 0; i < assets.Count; i++)
        {
            ProjectAssetItem item = assets[i];
            if (tokens.Length > 0 && !MatchesAnyAssetFilter(in item, tokens))
            {
                continue;
            }

            destination.Add(new AssetPickerOption(
                value: item.RelativePath,
                displayLabel: item.FileName,
                tooltip: item.RelativePath));
        }
    }

    private static bool MatchesAnyAssetFilter(in ProjectAssetItem item, string[] tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i];
            if (token.Length == 0 || token == "*")
            {
                return true;
            }

            if (token[0] == '.')
            {
                if (item.FileName.EndsWith(token, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (item.Category.ToString().Equals(token, StringComparison.OrdinalIgnoreCase) ||
                     item.RelativePath.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static float ReadNodeFloat(JsonNode? node, float fallback)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue(out float f) && float.IsFinite(f))
            {
                return f;
            }

            if (jv.TryGetValue(out double d) && double.IsFinite(d))
            {
                return (float)d;
            }

            if (jv.TryGetValue(out int i))
            {
                return i;
            }
        }

        return fallback;
    }

    private static int ReadNodeInt(JsonNode? node, int fallback)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue(out int i))
            {
                return i;
            }

            if (jv.TryGetValue(out float f) && float.IsFinite(f))
            {
                return (int)MathF.Round(f);
            }
        }

        return fallback;
    }

    private static bool ReadNodeBool(JsonNode? node, bool fallback)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue(out bool b))
            {
                return b;
            }

            if (jv.TryGetValue(out int i))
            {
                return i != 0;
            }
        }

        return fallback;
    }

    private static string ReadNodeString(JsonNode? node, string fallback)
    {
        if (node is JsonValue jv && jv.TryGetValue(out string? s) && s != null)
        {
            return s;
        }

        return fallback ?? string.Empty;
    }

    private static Vec3 ReadNodeVec3(JsonNode? node, Vec3 fallback)
    {
        if (node is JsonArray arr && arr.Count >= 3)
        {
            return new Vec3(
                ReadNodeFloat(arr[0], fallback.X),
                ReadNodeFloat(arr[1], fallback.Y),
                ReadNodeFloat(arr[2], fallback.Z));
        }

        if (node is JsonObject obj)
        {
            return new Vec3(
                ReadNodeFloat(obj["x"], fallback.X),
                ReadNodeFloat(obj["y"], fallback.Y),
                ReadNodeFloat(obj["z"], fallback.Z));
        }

        if (node is JsonValue jv && jv.TryGetValue(out string? s) && TryParseVec3(s, out Vec3 parsed))
        {
            return parsed;
        }

        return fallback;
    }

    private static ColorF ReadNodeColor(JsonNode? node, ColorF fallback)
    {
        if (node is JsonArray arr && arr.Count >= 3)
        {
            return new ColorF(
                ReadNodeFloat(arr[0], fallback.R),
                ReadNodeFloat(arr[1], fallback.G),
                ReadNodeFloat(arr[2], fallback.B),
                arr.Count >= 4 ? ReadNodeFloat(arr[3], fallback.A) : 1f);
        }

        if (node is JsonObject obj)
        {
            return new ColorF(
                ReadNodeFloat(obj["r"], fallback.R),
                ReadNodeFloat(obj["g"], fallback.G),
                ReadNodeFloat(obj["b"], fallback.B),
                ReadNodeFloat(obj["a"], fallback.A));
        }

        if (node is JsonValue jv && jv.TryGetValue(out string? s) && TryParseColor(s, out ColorF parsed))
        {
            return parsed;
        }

        return fallback;
    }

    private static bool TryGetStringProperty(JsonElement obj, string name, out string value)
    {
        if (obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString() ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetFloatProperty(JsonElement obj, string name, out float value)
    {
        if (obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetSingle(out float v) && float.IsFinite(v))
        {
            value = v;
            return true;
        }

        value = 0f;
        return false;
    }

    private static string[] ReadStringArrayNormalized(JsonElement obj, string name, bool ensureLeadingDot)
    {
        if (!obj.TryGetProperty(name, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var list = new List<string>();
        foreach (JsonElement elem in arr.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string raw = (elem.GetString() ?? string.Empty).Trim();
            if (raw.Length == 0)
            {
                continue;
            }

            if (ensureLeadingDot && raw[0] != '.')
            {
                raw = "." + raw;
            }

            list.Add(raw);
        }

        return list.Count == 0 ? Array.Empty<string>() : list.ToArray();
    }

    private static bool TryReadVec3Element(JsonElement elem, out Vec3 value)
    {
        value = Vec3.Zero;
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetSingle(out float scalar) && float.IsFinite(scalar))
        {
            value = new Vec3(scalar, scalar, scalar);
            return true;
        }

        if (elem.ValueKind == JsonValueKind.Array)
        {
            int count = elem.GetArrayLength();
            if (count >= 3 &&
                elem[0].TryGetSingle(out float x) &&
                elem[1].TryGetSingle(out float y) &&
                elem[2].TryGetSingle(out float z) &&
                float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z))
            {
                value = new Vec3(x, y, z);
                return true;
            }
        }
        else if (elem.ValueKind == JsonValueKind.Object)
        {
            float x = TryGetFloatProperty(elem, "x", out float px) ? px : 0f;
            float y = TryGetFloatProperty(elem, "y", out float py) ? py : 0f;
            float z = TryGetFloatProperty(elem, "z", out float pz) ? pz : 0f;
            value = new Vec3(x, y, z);
            return true;
        }
        else if (elem.ValueKind == JsonValueKind.String)
        {
            return TryParseVec3(elem.GetString(), out value);
        }

        return false;
    }

    private static bool TryReadColorElement(JsonElement elem, out ColorF value)
    {
        value = ColorF.White;
        if (elem.ValueKind == JsonValueKind.String)
        {
            return TryParseColor(elem.GetString(), out value);
        }

        if (elem.ValueKind == JsonValueKind.Array)
        {
            int count = elem.GetArrayLength();
            if (count >= 3 &&
                elem[0].TryGetSingle(out float r) &&
                elem[1].TryGetSingle(out float g) &&
                elem[2].TryGetSingle(out float b) &&
                float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b))
            {
                float a = 1f;
                if (count >= 4 && elem[3].TryGetSingle(out float pa) && float.IsFinite(pa))
                {
                    a = pa;
                }

                value = new ColorF(r, g, b, a);
                return true;
            }
        }
        else if (elem.ValueKind == JsonValueKind.Object)
        {
            float r = TryGetFloatProperty(elem, "r", out float pr) ? pr : 1f;
            float g = TryGetFloatProperty(elem, "g", out float pg) ? pg : 1f;
            float b = TryGetFloatProperty(elem, "b", out float pb) ? pb : 1f;
            float a = TryGetFloatProperty(elem, "a", out float pa) ? pa : 1f;
            value = new ColorF(r, g, b, a);
            return true;
        }

        return false;
    }

    private static bool TryParseHexColor(string hex, out ColorF value)
    {
        value = ColorF.White;
        ReadOnlySpan<char> digits = hex.AsSpan(1).Trim();
        if (digits.Length == 6 &&
            byte.TryParse(digits.Slice(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r6) &&
            byte.TryParse(digits.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g6) &&
            byte.TryParse(digits.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b6))
        {
            value = new ColorF(r6 / 255f, g6 / 255f, b6 / 255f, 1f);
            return true;
        }

        if (digits.Length == 8 &&
            byte.TryParse(digits.Slice(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r8) &&
            byte.TryParse(digits.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g8) &&
            byte.TryParse(digits.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b8) &&
            byte.TryParse(digits.Slice(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte a8))
        {
            value = new ColorF(r8 / 255f, g8 / 255f, b8 / 255f, a8 / 255f);
            return true;
        }

        return false;
    }

    private static float ClampSchemaFloat(float value, EditorSchemaFieldDefinition field)
    {
        if (field.HasMin && value < field.Min)
        {
            value = field.Min;
        }

        if (field.HasMax && value > field.Max)
        {
            value = field.Max;
        }

        return value;
    }

    private static int ClampSchemaInt(int value, EditorSchemaFieldDefinition field)
    {
        if (field.HasMin)
        {
            int minInt = (int)MathF.Round(field.Min);
            if (value < minInt)
            {
                value = minInt;
            }
        }

        if (field.HasMax)
        {
            int maxInt = (int)MathF.Round(field.Max);
            if (value > maxInt)
            {
                value = maxInt;
            }
        }

        return value;
    }

    private static uint PackColor(ColorF color)
    {
        byte r = (byte)Math.Clamp((int)MathF.Round(color.R * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(color.G * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(color.B * 255f), 0, 255);
        byte a = (byte)Math.Clamp((int)MathF.Round(color.A * 255f), 0, 255);
        return ImGuiFieldHelpers.PackRgba(r, g, b, a);
    }
}
