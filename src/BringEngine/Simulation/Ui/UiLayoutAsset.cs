using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Unicode;
using BringEngine.Assets;
using BringEngine.Assets.Data;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.RenderData;

namespace BringEngine.Simulation.Ui;

/// <summary>
/// Declarative unmanaged node definition inside a <see cref="UiLayoutAsset"/>.
/// Stored contiguously inside a <see cref="LinearArena"/> (zero managed references, zero GC).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct UiLayoutNodeData
{
    public StringId Id;
    public FixedString64 IdText;
    public FixedString64 Name;
    public int ParentIndex; // -1 for root
    public UiNodeKind Kind;
    public UiStyle Style;
    public FixedString256 Text;
    public FixedString256 AtlasRegionName;
    public FixedString256 FontName;
    public FixedString256 ShaderName;
    public FixedString256 TextShaderName;
    public float MinValue;
    public float MaxValue;
    public float DefaultFloat;
    public byte DefaultBool;
    public byte Visible;
}

/// <summary>
/// Arena-backed immutable declarative UI layout asset loaded from UTF-8 JSON (zero reflection, zero GC on render).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct UiLayoutAsset
{
    public const int CurrentSchemaVersion = 1;
    public const UiScaleMode DefaultScaleMode = UiScaleMode.Expand;
    public const float DefaultScaleMatch = 1f;

    public int SchemaVersion;
    public FixedString64 Name;
    public float ReferenceWidth;
    public float ReferenceHeight;
    public UiScaleMode ScaleMode;
    public float ScaleMatch;
    public UiLayoutNodeData* Nodes;
    public int NodeCount;
}

/// <summary>
/// Per-node runtime widget interaction and override state owned by a <see cref="UiLayoutState"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct UiLayoutWidgetRuntime
{
    public byte Clicked;
    public byte Changed;
    public byte BoolValue;
    public byte HasTextOverride;
    public float FloatValue;
    public FixedString256 TextOverride;
    public FixedString256 InputBuffer;
}

/// <summary>
/// Arena-backed runtime state paired with a <see cref="UiLayoutAsset"/> for zero-GC rendering and widget queries.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct UiLayoutState
{
    public UiLayoutWidgetRuntime* Widgets;
    public int WidgetCount;
    public NativeHashMap<int> IdToNodeIndex;
}

/// <summary>
/// Zero-OOP, zero-reflection declarative UI layout loader, serializer, and zero-GC runtime renderer.
/// Supports both flat <c>nodes</c> arrays (via <c>parentIndex</c>) and nested <c>children</c> hierarchies.
/// </summary>
public static unsafe class UiLayoutSystem
{
    private const int MaxNodesPerLayout = 16384;
    private const int MaxTreeDepth = 64;
    private const int StackNodeCap = 1024;

    // =========================================================================
    // LOADING & SERIALIZATION (ZERO REFLECTION — Utf8JsonReader / Utf8JsonWriter)
    // =========================================================================

    /// <summary>
    /// Parses a UTF-8 JSON declarative UI layout into <paramref name="dstArena"/> using a 2-pass zero-reflection reader.
    /// Rolls back <paramref name="dstArena"/> via <see cref="ArenaMarker"/> on any parse error, validation error, or OOM.
    /// </summary>
    public static bool TryLoadFromBytes(
        ReadOnlySpan<byte> jsonUtf8,
        ref LinearArena dstArena,
        out UiLayoutAsset asset,
        out string error)
    {
        asset = default;
        error = string.Empty;

        if (jsonUtf8.IsEmpty)
        {
            error = "UI layout JSON input is empty.";
            return false;
        }

        // Strip optional UTF-8 BOM
        if (jsonUtf8.Length >= 3 && jsonUtf8[0] == 0xEF && jsonUtf8[1] == 0xBB && jsonUtf8[2] == 0xBF)
        {
            jsonUtf8 = jsonUtf8.Slice(3);
            if (jsonUtf8.IsEmpty)
            {
                error = "UI layout JSON input contains only a BOM.";
                return false;
            }
        }

        var readerOptions = new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            MaxDepth = 128,
        };

        ArenaMarker mark = dstArena.SaveMarker();
        try
        {
            // Pass 1: Validate root structure and count exact total nodes
            int nodeCount = 0;
            {
                var reader = new Utf8JsonReader(jsonUtf8, readerOptions);
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                {
                    error = "UI layout JSON root must be an object.";
                    dstArena.Rollback(mark);
                    return false;
                }

                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject)
                    {
                        break;
                    }

                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        error = "Unexpected token in UI layout root object.";
                        dstArena.Rollback(mark);
                        return false;
                    }

                    ReadOnlySpan<byte> propName = reader.ValueSpan;
                    if (!reader.Read())
                    {
                        error = "Unexpected end of UI layout JSON.";
                        dstArena.Rollback(mark);
                        return false;
                    }

                    if (NameEqualsIgnoreCase(propName, "nodes"u8))
                    {
                        if (reader.TokenType != JsonTokenType.StartArray)
                        {
                            error = "'nodes' property must be an array.";
                            dstArena.Rollback(mark);
                            return false;
                        }

                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (reader.TokenType != JsonTokenType.StartObject)
                            {
                                error = "Each entry in 'nodes' must be an object.";
                                dstArena.Rollback(mark);
                                return false;
                            }

                            if (!CountNodeSubtree(ref reader, 0, ref nodeCount, out error))
                            {
                                dstArena.Rollback(mark);
                                return false;
                            }
                        }
                    }
                    else if (NameEqualsIgnoreCase(propName, "root"u8))
                    {
                        if (reader.TokenType != JsonTokenType.StartObject)
                        {
                            error = "'root' property must be an object.";
                            dstArena.Rollback(mark);
                            return false;
                        }

                        if (!CountNodeSubtree(ref reader, 0, ref nodeCount, out error))
                        {
                            dstArena.Rollback(mark);
                            return false;
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }

                // Ensure no trailing invalid tokens exist after root object
                if (reader.Read())
                {
                    error = "Unexpected trailing data after UI layout JSON root object.";
                    dstArena.Rollback(mark);
                    return false;
                }
            }

            // Allocate exact node table in dstArena
            UiLayoutNodeData* nodes = nodeCount > 0 ? dstArena.Alloc<UiLayoutNodeData>(nodeCount, 64) : null;

            // Pass 2: Populate header and node array
            int schemaVersion = UiLayoutAsset.CurrentSchemaVersion;
            FixedString64 layoutName = default;
            float referenceWidth = 1280f;
            float referenceHeight = 720f;
            UiScaleMode scaleMode = UiLayoutAsset.DefaultScaleMode;
            float scaleMatch = UiLayoutAsset.DefaultScaleMatch;
            int writeIndex = 0;

            {
                var reader = new Utf8JsonReader(jsonUtf8, readerOptions);
                reader.Read(); // StartObject (already validated in Pass 1)

                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject)
                    {
                        break;
                    }

                    ReadOnlySpan<byte> propName = reader.ValueSpan;
                    reader.Read();

                    if (NameEqualsIgnoreCase(propName, "schemaVersion"u8))
                    {
                        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out schemaVersion))
                        {
                            error = "'schemaVersion' must be an integer.";
                            dstArena.Rollback(mark);
                            return false;
                        }
                    }
                    else if (NameEqualsIgnoreCase(propName, "name"u8))
                    {
                        if (reader.TokenType == JsonTokenType.String)
                        {
                            layoutName = ReadFixedString64(ref reader);
                        }
                        else if (reader.TokenType != JsonTokenType.Null)
                        {
                            error = "'name' must be a string.";
                            dstArena.Rollback(mark);
                            return false;
                        }
                    }
                    else if (NameEqualsIgnoreCase(propName, "referenceWidth"u8))
                    {
                        if (!TryReadFiniteFloat(ref reader, out referenceWidth))
                        {
                            error = "'referenceWidth' must be a finite number.";
                            dstArena.Rollback(mark);
                            return false;
                        }
                    }
                    else if (NameEqualsIgnoreCase(propName, "referenceHeight"u8))
                    {
                        if (!TryReadFiniteFloat(ref reader, out referenceHeight))
                        {
                            error = "'referenceHeight' must be a finite number.";
                            dstArena.Rollback(mark);
                            return false;
                        }
                    }
                    else if (NameEqualsIgnoreCase(propName, "scaleMode"u8))
                    {
                        if (reader.TokenType == JsonTokenType.Null)
                        {
                            scaleMode = UiLayoutAsset.DefaultScaleMode;
                        }
                        else if (!TryParseScaleMode(ref reader, out scaleMode))
                        {
                            error = "'scaleMode' must be a valid UiScaleMode (ConstantPixelSize, Expand, MatchWidthOrHeight, Shrink, or 0..3).";
                            dstArena.Rollback(mark);
                            return false;
                        }
                    }
                    else if (NameEqualsIgnoreCase(propName, "scaleMatch"u8))
                    {
                        if (reader.TokenType == JsonTokenType.Null)
                        {
                            scaleMatch = UiLayoutAsset.DefaultScaleMatch;
                        }
                        else if (!TryReadFiniteFloat(ref reader, out scaleMatch))
                        {
                            error = "'scaleMatch' must be a finite number in [0..1].";
                            dstArena.Rollback(mark);
                            return false;
                        }
                        else
                        {
                            scaleMatch = DetMath.Clamp01(scaleMatch);
                        }
                    }
                    else if (NameEqualsIgnoreCase(propName, "nodes"u8))
                    {
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (!ParseNodeSubtree(ref reader, nodes, nodeCount, ref writeIndex, -1, 0, out error))
                            {
                                dstArena.Rollback(mark);
                                return false;
                            }
                        }
                    }
                    else if (NameEqualsIgnoreCase(propName, "root"u8))
                    {
                        if (!ParseNodeSubtree(ref reader, nodes, nodeCount, ref writeIndex, -1, 0, out error))
                        {
                            dstArena.Rollback(mark);
                            return false;
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
            }

            if (schemaVersion < 1 || schemaVersion > UiLayoutAsset.CurrentSchemaVersion)
            {
                error = $"Unsupported UI layout schemaVersion {schemaVersion} (expected 1..{UiLayoutAsset.CurrentSchemaVersion}).";
                dstArena.Rollback(mark);
                return false;
            }

            if (!float.IsFinite(referenceWidth) || referenceWidth <= 0f ||
                !float.IsFinite(referenceHeight) || referenceHeight <= 0f)
            {
                error = $"Invalid reference dimensions ({referenceWidth}x{referenceHeight}); both must be finite and > 0.";
                dstArena.Rollback(mark);
                return false;
            }

            if (writeIndex != nodeCount)
            {
                error = $"UI layout node count mismatch (counted {nodeCount}, parsed {writeIndex}).";
                dstArena.Rollback(mark);
                return false;
            }

            if (!ValidateHierarchy(nodes, nodeCount, out error))
            {
                dstArena.Rollback(mark);
                return false;
            }

            asset = new UiLayoutAsset
            {
                SchemaVersion = schemaVersion,
                Name = layoutName,
                ReferenceWidth = referenceWidth,
                ReferenceHeight = referenceHeight,
                ScaleMode = scaleMode,
                ScaleMatch = scaleMatch,
                Nodes = nodes,
                NodeCount = nodeCount,
            };
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            dstArena.Rollback(mark);
            asset = default;
            error = $"Failed parsing UI layout JSON: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Loads a declarative UI layout JSON file from disk into <paramref name="dstArena"/>.
    /// Rolls back <paramref name="dstArena"/> on error.
    /// </summary>
    public static bool TryLoadFromFile(
        string path,
        ref LinearArena dstArena,
        out UiLayoutAsset asset,
        out string error)
    {
        asset = default;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "UI layout file path is null or empty.";
            return false;
        }

        if (!File.Exists(path))
        {
            error = $"UI layout file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return TryLoadFromBytes(bytes, ref dstArena, out asset, out error);
        }
        catch (Exception ex)
        {
            asset = default;
            error = $"Failed reading UI layout file '{path}': {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Serializes a <see cref="UiLayoutAsset"/> to canonical UTF-8 JSON using <see cref="Utf8JsonWriter"/> (zero reflection).
    /// </summary>
    public static byte[] SerializeToUtf8(in UiLayoutAsset asset, bool indented = true)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        var options = new JsonWriterOptions
        {
            Indented = indented,
        };

        using (var writer = new Utf8JsonWriter(buffer, options))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion"u8, asset.SchemaVersion > 0 ? asset.SchemaVersion : UiLayoutAsset.CurrentSchemaVersion);

            AuthoringJsonHelper.WriteFixedString64(writer, "name"u8, in asset.Name);
            float refW = float.IsFinite(asset.ReferenceWidth) && asset.ReferenceWidth > 0f ? asset.ReferenceWidth : 1280f;
            float refH = float.IsFinite(asset.ReferenceHeight) && asset.ReferenceHeight > 0f ? asset.ReferenceHeight : 720f;
            writer.WriteNumber("referenceWidth"u8, refW);
            writer.WriteNumber("referenceHeight"u8, refH);
            UiScaleMode safeScaleMode = (byte)asset.ScaleMode <= (byte)UiScaleMode.Shrink
                ? asset.ScaleMode
                : UiLayoutAsset.DefaultScaleMode;
            float safeScaleMatch = DetMath.Clamp01(AuthoringJsonHelper.SafeFloat(asset.ScaleMatch, UiLayoutAsset.DefaultScaleMatch));
            writer.WriteString("scaleMode"u8, FormatScaleMode(safeScaleMode));
            writer.WriteNumber("scaleMatch"u8, safeScaleMatch);

            writer.WriteStartArray("nodes"u8);
            if (asset.Nodes != null && asset.NodeCount > 0)
            {
                for (int i = 0; i < asset.NodeCount; i++)
                {
                    UiLayoutNodeData* n = asset.Nodes + i;
                    writer.WriteStartObject();

                    AuthoringJsonHelper.WriteFixedString64(writer, "id"u8, in n->IdText);
                    AuthoringJsonHelper.WriteFixedString64(writer, "name"u8, in n->Name);
                    writer.WriteNumber("parentIndex"u8, n->ParentIndex);
                    writer.WriteString("kind"u8, FormatNodeKind(n->Kind));
                    writer.WriteBoolean("visible"u8, n->Visible != 0);
                    AuthoringJsonHelper.WriteFixedString256(writer, "text"u8, in n->Text);
                    AuthoringJsonHelper.WriteFixedString256(writer, "atlasRegion"u8, in n->AtlasRegionName);
                    AuthoringJsonHelper.WriteFixedString256(writer, "font"u8, in n->FontName);
                    if (n->ShaderName.Length > 0)
                    {
                        AuthoringJsonHelper.WriteFixedString256(writer, "shader"u8, in n->ShaderName);
                    }

                    if (n->TextShaderName.Length > 0)
                    {
                        AuthoringJsonHelper.WriteFixedString256(writer, "textShader"u8, in n->TextShaderName);
                    }

                    writer.WriteNumber("min"u8, AuthoringJsonHelper.SafeFloat(n->MinValue));
                    writer.WriteNumber("max"u8, AuthoringJsonHelper.SafeFloat(n->MaxValue, 1f));
                    writer.WriteNumber("defaultFloat"u8, AuthoringJsonHelper.SafeFloat(n->DefaultFloat));
                    writer.WriteBoolean("defaultBool"u8, n->DefaultBool != 0);

                    WriteStyleObject(writer, in n->Style);

                    writer.WriteEndObject();
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Atomically saves a <see cref="UiLayoutAsset"/> to disk via same-directory <c>.tmp</c> write, flush, and replace.
    /// </summary>
    public static void SaveToFile(string path, in UiLayoutAsset asset, bool indented = true)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("UI layout file path cannot be null or empty.", nameof(path));
        }

        byte[] utf8 = SerializeToUtf8(in asset, indented);
        AuthoringJsonHelper.AtomicWriteAllBytes(path, utf8);
    }

    // =========================================================================
    // STATE CREATION & ZERO-GC RUNTIME RENDERING
    // =========================================================================

    /// <summary>
    /// Allocates and initializes a <see cref="UiLayoutState"/> in <paramref name="arena"/> for <paramref name="asset"/>.
    /// Copies <c>DefaultBool</c>, <c>DefaultFloat</c>, initializes <c>InputBuffer</c> for <see cref="UiNodeKind.TextInput"/>,
    /// and populates <c>IdToNodeIndex</c>.
    /// </summary>
    public static UiLayoutState CreateState(ref LinearArena arena, in UiLayoutAsset asset)
    {
        if (asset.Nodes == null || asset.NodeCount <= 0)
        {
            return default;
        }

        ArenaMarker mark = arena.SaveMarker();
        try
        {
            int count = asset.NodeCount;
            UiLayoutWidgetRuntime* widgets = arena.Alloc<UiLayoutWidgetRuntime>(count, 64);
            NativeHashMap<int> idMap = NativeHashMap<int>.Create(ref arena, count);

            for (int i = 0; i < count; i++)
            {
                UiLayoutNodeData* node = asset.Nodes + i;
                widgets[i].BoolValue = node->DefaultBool != 0 ? (byte)1 : (byte)0;
                widgets[i].FloatValue = node->DefaultFloat;

                if (node->Kind == UiNodeKind.TextInput)
                {
                    widgets[i].InputBuffer = node->Text;
                }

                if (node->Id.IsValid)
                {
                    idMap.Set(node->Id.Value, i);
                }
            }

            return new UiLayoutState
            {
                Widgets = widgets,
                WidgetCount = count,
                IdToNodeIndex = idMap,
            };
        }
        catch
        {
            arena.Rollback(mark);
            throw;
        }
    }

    /// <summary>
    /// Renders a declarative <see cref="UiLayoutAsset"/> into <paramref name="ui"/> with 0 GC allocations.
    /// Uses iterative parent-child traversal with cycle and depth protection, resolves named fonts and sprite
    /// regions from <paramref name="assets"/> without heap allocations, and updates per-widget state in <paramref name="state"/>.
    /// </summary>
    public static void Render(
        ref UiContext ui,
        in UiLayoutAsset asset,
        ref UiLayoutState state,
        in InputState input,
        in AssetRegistry assets)
    {
        // Clear per-frame transient flags across all widget slots before early-out
        // (including hidden/tail widgets when the layout shrinks or becomes empty)
        if (state.Widgets != null && state.WidgetCount > 0)
        {
            for (int i = 0; i < state.WidgetCount; i++)
            {
                state.Widgets[i].Clicked = 0;
                state.Widgets[i].Changed = 0;
            }
        }

        int count = asset.NodeCount;
        if (asset.Nodes == null || count <= 0)
        {
            return;
        }

        if (count <= StackNodeCap)
        {
            int* firstChild = stackalloc int[count];
            int* lastChild = stackalloc int[count];
            int* nextSibling = stackalloc int[count];
            byte* visited = stackalloc byte[count];

            RenderWithBuffers(ref ui, in asset, ref state, in input, in assets, firstChild, lastChild, nextSibling, visited);
        }
        else
        {
            nuint intBytes = (nuint)count * (nuint)sizeof(int);
            nuint visitedBytes = (nuint)count;
            int* firstChild = (int*)NativeMemoryTracker.AlignedAlloc(intBytes, 64);
            int* lastChild = null;
            int* nextSibling = null;
            byte* visited = null;
            try
            {
                lastChild = (int*)NativeMemoryTracker.AlignedAlloc(intBytes, 64);
                nextSibling = (int*)NativeMemoryTracker.AlignedAlloc(intBytes, 64);
                visited = (byte*)NativeMemoryTracker.AlignedAlloc(visitedBytes, 64);

                RenderWithBuffers(ref ui, in asset, ref state, in input, in assets, firstChild, lastChild, nextSibling, visited);
            }
            finally
            {
                if (visited != null)
                {
                    NativeMemoryTracker.AlignedFree(visited, visitedBytes);
                }

                if (nextSibling != null)
                {
                    NativeMemoryTracker.AlignedFree(nextSibling, intBytes);
                }

                if (lastChild != null)
                {
                    NativeMemoryTracker.AlignedFree(lastChild, intBytes);
                }

                if (firstChild != null)
                {
                    NativeMemoryTracker.AlignedFree(firstChild, intBytes);
                }
            }
        }
    }

    // =========================================================================
    // ZERO-GC WIDGET STATE QUERIES & MUTATORS
    // =========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool WasClicked(in UiLayoutState state, StringId id)
        => TryResolveWidgetIndex(in state, id, out int idx) && state.Widgets[idx].Clicked != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool WasChanged(in UiLayoutState state, StringId id)
        => TryResolveWidgetIndex(in state, id, out int idx) && state.Widgets[idx].Changed != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool GetToggle(in UiLayoutState state, StringId id)
        => TryResolveWidgetIndex(in state, id, out int idx) && state.Widgets[idx].BoolValue != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool SetToggle(ref UiLayoutState state, StringId id, bool value)
    {
        if (!TryResolveWidgetIndex(in state, id, out int idx))
        {
            return false;
        }

        state.Widgets[idx].BoolValue = (byte)(value ? 1 : 0);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float GetSlider(in UiLayoutState state, StringId id)
        => TryResolveWidgetIndex(in state, id, out int idx) ? state.Widgets[idx].FloatValue : 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool SetSlider(ref UiLayoutState state, StringId id, float value)
    {
        if (!TryResolveWidgetIndex(in state, id, out int idx))
        {
            return false;
        }

        state.Widgets[idx].FloatValue = value;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float GetProgress(in UiLayoutState state, StringId id)
        => TryResolveWidgetIndex(in state, id, out int idx) ? state.Widgets[idx].FloatValue : 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool SetProgress(ref UiLayoutState state, StringId id, float value)
    {
        if (!TryResolveWidgetIndex(in state, id, out int idx))
        {
            return false;
        }

        state.Widgets[idx].FloatValue = value;
        return true;
    }

    public static bool SetText(ref UiLayoutState state, StringId id, ReadOnlySpan<char> text)
    {
        if (!TryResolveWidgetIndex(in state, id, out int idx))
        {
            return false;
        }

        state.Widgets[idx].TextOverride = FixedString256.From(text);
        state.Widgets[idx].HasTextOverride = 1;
        return true;
    }

    public static bool ClearTextOverride(ref UiLayoutState state, StringId id)
    {
        if (!TryResolveWidgetIndex(in state, id, out int idx))
        {
            return false;
        }

        state.Widgets[idx].HasTextOverride = 0;
        state.Widgets[idx].TextOverride = default;
        return true;
    }

    public static bool TryGetTextInput(in UiLayoutState state, StringId id, out FixedString256 value)
    {
        if (!TryResolveWidgetIndex(in state, id, out int idx))
        {
            value = default;
            return false;
        }

        value = state.Widgets[idx].InputBuffer;
        return true;
    }

    public static bool SetTextInput(ref UiLayoutState state, StringId id, ReadOnlySpan<char> value)
    {
        if (!TryResolveWidgetIndex(in state, id, out int idx))
        {
            return false;
        }

        state.Widgets[idx].InputBuffer = FixedString256.From(value);
        return true;
    }

    /// <summary>
    /// Returns true when <paramref name="nodeIndex"/> and every ancestor along its <c>ParentIndex</c> chain
    /// has <c>Visible != 0</c>. Handles out-of-range parents and malformed cycles safely with 0 allocations.
    /// </summary>
    public static bool IsNodeEffectivelyVisible(in UiLayoutAsset asset, int nodeIndex)
    {
        if (asset.Nodes == null || (uint)nodeIndex >= (uint)asset.NodeCount)
        {
            return false;
        }

        int count = asset.NodeCount;
        int cur = nodeIndex;
        int guard = count;
        while ((uint)cur < (uint)count && guard-- > 0)
        {
            if (asset.Nodes[cur].Visible == 0)
            {
                return false;
            }

            int p = asset.Nodes[cur].ParentIndex;
            if (p < 0 || p == cur)
            {
                break;
            }

            cur = p;
        }

        return true;
    }

    // =========================================================================
    // INTERNAL ZERO-GC RENDER TRAVERSAL HELPERS
    // =========================================================================

    private static void RenderWithBuffers(
        ref UiContext ui,
        in UiLayoutAsset asset,
        ref UiLayoutState state,
        in InputState input,
        in AssetRegistry assets,
        int* firstChild,
        int* lastChild,
        int* nextSibling,
        byte* visited)
    {
        int count = asset.NodeCount;
        for (int i = 0; i < count; i++)
        {
            firstChild[i] = -1;
            lastChild[i] = -1;
            nextSibling[i] = -1;
            visited[i] = 0;
        }

        int rootFirst = -1;
        int rootLast = -1;

        for (int i = 0; i < count; i++)
        {
            int parent = asset.Nodes[i].ParentIndex;
            if (parent == -1)
            {
                if (rootFirst < 0)
                {
                    rootFirst = i;
                    rootLast = i;
                }
                else
                {
                    nextSibling[rootLast] = i;
                    rootLast = i;
                }
            }
            else if ((uint)parent < (uint)count && parent != i)
            {
                if (firstChild[parent] < 0)
                {
                    firstChild[parent] = i;
                    lastChild[parent] = i;
                }
                else
                {
                    nextSibling[lastChild[parent]] = i;
                    lastChild[parent] = i;
                }
            }
        }

        char* charBuf = stackalloc char[FixedString256.MaxBytes];
        Span<char> charScratch = new Span<char>(charBuf, FixedString256.MaxBytes);

        int* stackNextChild = stackalloc int[MaxTreeDepth];
        byte* stackCloseKind = stackalloc byte[MaxTreeDepth];

        int rootIdx = rootFirst;
        while (rootIdx >= 0)
        {
            int nextRoot = nextSibling[rootIdx];
            if (visited[rootIdx] == 0)
            {
                visited[rootIdx] = 1;
                if (asset.Nodes[rootIdx].Visible != 0)
                {
                    byte rootClose = RenderSingleNode(ref ui, in asset, ref state, in input, in assets, rootIdx, charScratch);
                    if (rootClose != 0)
                    {
                        int depth = 1;
                        stackNextChild[0] = firstChild[rootIdx];
                        stackCloseKind[0] = rootClose;

                        while (depth > 0)
                        {
                            int frame = depth - 1;
                            int child = stackNextChild[frame];
                            if (child < 0)
                            {
                                byte closeKind = stackCloseKind[frame];
                                depth--;
                                CloseContainer(ref ui, closeKind);
                                continue;
                            }

                            stackNextChild[frame] = nextSibling[child];

                            if (visited[child] != 0)
                            {
                                continue;
                            }

                            visited[child] = 1;
                            if (asset.Nodes[child].Visible == 0)
                            {
                                continue;
                            }

                            byte childClose = RenderSingleNode(ref ui, in asset, ref state, in input, in assets, child, charScratch);
                            if (childClose != 0)
                            {
                                if (depth < MaxTreeDepth)
                                {
                                    stackNextChild[depth] = firstChild[child];
                                    stackCloseKind[depth] = childClose;
                                    depth++;
                                }
                                else
                                {
                                    CloseContainer(ref ui, childClose);
                                }
                            }
                        }
                    }
                }
            }

            rootIdx = nextRoot;
        }
    }

    private static byte RenderSingleNode(
        ref UiContext ui,
        in UiLayoutAsset asset,
        ref UiLayoutState state,
        in InputState input,
        in AssetRegistry assets,
        int nodeIndex,
        Span<char> charScratch)
    {
        UiLayoutNodeData* node = asset.Nodes + nodeIndex;
        StringId nodeId = node->Id.IsValid ? node->Id : FallbackNodeId(nodeIndex);

        UiStyle localStyle = node->Style;

        // Zero-GC font resolution from AssetRegistry
        int fontLen = Math.Clamp(node->FontName.Length, 0, FixedString256.MaxBytes);
        if (fontLen > 0 && assets.FontByName.Capacity > 0)
        {
            StringId fontKey = StringId.HashUtf8(new ReadOnlySpan<byte>(node->FontName.Data, fontLen));
            FontHandle fontHandle = AssetSystem.FindFont(in assets, fontKey);
            if (fontHandle.IsValid && AssetSystem.TryGetFont(in assets, fontHandle) != null)
            {
                localStyle.Font = fontHandle;
            }
        }

        // Zero-GC atlas sprite region resolution from AssetRegistry
        SpriteRegionData resolvedRegion = default;
        int regionLen = Math.Clamp(node->AtlasRegionName.Length, 0, FixedString256.MaxBytes);
        if (regionLen > 0 && assets.SpriteRegionByName.Capacity > 0)
        {
            StringId regionKey = StringId.HashUtf8(new ReadOnlySpan<byte>(node->AtlasRegionName.Data, regionLen));
            if (AssetSystem.TryFindSpriteRegion(in assets, regionKey, out SpriteRegionData foundRegion))
            {
                resolvedRegion = foundRegion;
                if (node->Kind != UiNodeKind.Image)
                {
                    localStyle.BackgroundRegion = foundRegion;
                }
            }
        }

        // Zero-GC custom shader resolution from AssetRegistry
        int shaderLen = Math.Clamp(node->ShaderName.Length, 0, FixedString256.MaxBytes);
        if (shaderLen > 0 && assets.ShaderByName.Capacity > 0)
        {
            ReadOnlySpan<byte> shaderSpan = TrimAsciiWhitespace(new ReadOnlySpan<byte>(node->ShaderName.Data, shaderLen));
            if (shaderSpan.Length > 0)
            {
                StringId shaderKey = StringId.HashUtf8(shaderSpan);
                if (AssetSystem.TryFindShader(in assets, shaderKey, out ShaderHandle foundShader))
                {
                    localStyle.CustomShader = foundShader;
                }
            }
        }

        int textShaderLen = Math.Clamp(node->TextShaderName.Length, 0, FixedString256.MaxBytes);
        if (textShaderLen > 0 && assets.ShaderByName.Capacity > 0)
        {
            ReadOnlySpan<byte> textShaderSpan = TrimAsciiWhitespace(new ReadOnlySpan<byte>(node->TextShaderName.Data, textShaderLen));
            if (textShaderSpan.Length > 0)
            {
                StringId textShaderKey = StringId.HashUtf8(textShaderSpan);
                if (AssetSystem.TryFindShader(in assets, textShaderKey, out ShaderHandle foundTextShader))
                {
                    localStyle.TextCustomShader = foundTextShader;
                }
            }
        }

        UiLayoutWidgetRuntime* rt = (state.Widgets != null && nodeIndex < state.WidgetCount)
            ? state.Widgets + nodeIndex
            : null;

        switch (node->Kind)
        {
            case UiNodeKind.Container:
                UiSystem.BeginContainer(ref ui, nodeId, in localStyle);
                return 1;

            case UiNodeKind.ScrollArea:
                UiSystem.BeginScrollArea(ref ui, nodeId, in localStyle);
                return 2;

            case UiNodeKind.Label:
            {
                ReadOnlySpan<char> textSpan = ResolveNodeTextSpan(node, rt, charScratch);
                UiSystem.Label(ref ui, nodeId, textSpan, in localStyle, in assets);
                return 0;
            }

            case UiNodeKind.Image:
            {
                ColorF tint = localStyle.BackgroundColor.A > 0.002f ? localStyle.BackgroundColor : ColorF.White;
                UiSystem.Image(ref ui, nodeId, in resolvedRegion, in localStyle, tint);
                return 0;
            }

            case UiNodeKind.Button:
            {
                ReadOnlySpan<char> textSpan = ResolveNodeTextSpan(node, rt, charScratch);
                bool clicked = UiSystem.Button(ref ui, nodeId, textSpan, in localStyle, in assets);
                if (rt != null)
                {
                    rt->Clicked = (byte)(clicked ? 1 : 0);
                }

                return 0;
            }

            case UiNodeKind.Toggle:
            {
                ReadOnlySpan<char> textSpan = ResolveNodeTextSpan(node, rt, charScratch);
                bool checkedVal = rt != null ? rt->BoolValue != 0 : node->DefaultBool != 0;
                bool changed = UiSystem.Toggle(ref ui, nodeId, textSpan, ref checkedVal, in localStyle, in assets);
                if (rt != null)
                {
                    rt->BoolValue = (byte)(checkedVal ? 1 : 0);
                    rt->Changed = (byte)(changed ? 1 : 0);
                }

                return 0;
            }

            case UiNodeKind.Slider:
            {
                float val = rt != null ? rt->FloatValue : node->DefaultFloat;
                float minVal = node->MinValue;
                float maxVal = node->MaxValue > minVal ? node->MaxValue : minVal + 1f;
                bool changed = UiSystem.Slider(ref ui, nodeId, ref val, minVal, maxVal, in localStyle, in input);
                if (rt != null)
                {
                    rt->FloatValue = val;
                    rt->Changed = (byte)(changed ? 1 : 0);
                }

                return 0;
            }

            case UiNodeKind.ProgressBar:
            {
                float val = rt != null ? rt->FloatValue : node->DefaultFloat;
                float span = node->MaxValue - node->MinValue;
                float progress01 = span > 1e-6f
                    ? DetMath.Clamp01((val - node->MinValue) / span)
                    : DetMath.Clamp01(val);
                UiSystem.ProgressBar(ref ui, nodeId, progress01, in localStyle);
                return 0;
            }

            case UiNodeKind.TextInput:
            {
                if (rt != null)
                {
                    bool changed = UiSystem.TextInput(ref ui, nodeId, ref rt->InputBuffer, in localStyle, in input, in assets);
                    rt->Changed = (byte)(changed ? 1 : 0);
                }
                else
                {
                    FixedString256 tempBuf = node->Text;
                    UiSystem.TextInput(ref ui, nodeId, ref tempBuf, in localStyle, in input, in assets);
                }

                return 0;
            }

            default:
                return 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CloseContainer(ref UiContext ui, byte closeKind)
    {
        if (closeKind == 2)
        {
            UiSystem.EndScrollArea(ref ui);
        }
        else if (closeKind == 1)
        {
            UiSystem.EndContainer(ref ui);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<char> ResolveNodeTextSpan(
        UiLayoutNodeData* node,
        UiLayoutWidgetRuntime* rt,
        Span<char> charScratch)
    {
        FixedString256* src = (rt != null && rt->HasTextOverride != 0) ? &rt->TextOverride : &node->Text;
        int len = Math.Clamp(src->Length, 0, FixedString256.MaxBytes);
        if (len <= 0)
        {
            return ReadOnlySpan<char>.Empty;
        }

        ReadOnlySpan<byte> utf8 = new ReadOnlySpan<byte>(src->Data, len);
        Utf8.ToUtf16(utf8, charScratch, out _, out int charsWritten, replaceInvalidSequences: true, isFinalBlock: true);
        return charScratch.Slice(0, charsWritten);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> bytes)
    {
        int start = 0;
        int end = bytes.Length;
        while (start < end && IsAsciiWhitespace(bytes[start]))
        {
            start++;
        }

        while (end > start && IsAsciiWhitespace(bytes[end - 1]))
        {
            end--;
        }

        return bytes.Slice(start, end - start);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiWhitespace(byte b)
    {
        return b == (byte)' ' || (b >= (byte)'\t' && b <= (byte)'\r');
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static StringId FallbackNodeId(int index)
    {
        ulong h = 0x9E3779B97F4A7C15UL ^ ((ulong)(index + 1) * 0xBF58476D1CE4E5B9UL);
        h ^= h >> 30;
        h *= 0x94D049BB133111EBUL;
        h ^= h >> 31;
        return new StringId(h == 0 ? 1UL : h);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryResolveWidgetIndex(in UiLayoutState state, StringId id, out int index)
    {
        if (!id.IsValid || state.Widgets == null || state.WidgetCount <= 0 || state.IdToNodeIndex.Capacity <= 0)
        {
            index = -1;
            return false;
        }

        if (state.IdToNodeIndex.TryGet(id.Value, out int idx) && (uint)idx < (uint)state.WidgetCount)
        {
            index = idx;
            return true;
        }

        index = -1;
        return false;
    }

    // =========================================================================
    // INTERNAL JSON PARSING & VALIDATION HELPERS
    // =========================================================================

    private static bool CountNodeSubtree(ref Utf8JsonReader reader, int depth, ref int count, out string error)
    {
        error = string.Empty;
        if (depth >= MaxTreeDepth)
        {
            error = $"UI layout nesting depth exceeds maximum ({MaxTreeDepth}).";
            return false;
        }

        count++;
        if (count > MaxNodesPerLayout)
        {
            error = $"UI layout exceeds maximum node count ({MaxNodesPerLayout}).";
            return false;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token inside UI layout node object.";
                return false;
            }

            ReadOnlySpan<byte> prop = reader.ValueSpan;
            if (!reader.Read())
            {
                error = "Unexpected end of JSON inside UI layout node object.";
                return false;
            }

            if (NameEqualsIgnoreCase(prop, "children"u8))
            {
                if (reader.TokenType == JsonTokenType.Null)
                {
                    continue;
                }

                if (reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "'children' property must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        error = "Each entry in 'children' must be an object.";
                        return false;
                    }

                    if (!CountNodeSubtree(ref reader, depth + 1, ref count, out error))
                    {
                        return false;
                    }
                }
            }
            else
            {
                reader.Skip();
            }
        }

        error = "Unterminated UI layout node object.";
        return false;
    }

    private static bool ParseNodeSubtree(
        ref Utf8JsonReader reader,
        UiLayoutNodeData* nodes,
        int capacity,
        ref int writeIndex,
        int implicitParent,
        int depth,
        out string error)
    {
        error = string.Empty;
        if (depth >= MaxTreeDepth)
        {
            error = $"UI layout nesting depth exceeds maximum ({MaxTreeDepth}).";
            return false;
        }

        if (writeIndex >= capacity)
        {
            error = "UI layout node count exceeded pre-counted buffer.";
            return false;
        }

        int myIdx = writeIndex++;
        UiLayoutNodeData* node = nodes + myIdx;
        *node = default;
        node->ParentIndex = implicitParent;
        node->Kind = UiNodeKind.Container;
        node->Style = UiStyle.DefaultContainer();
        node->MinValue = 0f;
        node->MaxValue = 1f;
        node->DefaultFloat = 0f;
        node->DefaultBool = 0;
        node->Visible = 1;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = $"Unexpected token inside UI layout node {myIdx}.";
                return false;
            }

            ReadOnlySpan<byte> prop = reader.ValueSpan;
            if (!reader.Read())
            {
                error = $"Unexpected end of JSON inside UI layout node {myIdx}.";
                return false;
            }

            if (NameEqualsIgnoreCase(prop, "id"u8))
            {
                if (!AuthoringJsonHelper.TryReadFixedString64(ref reader, out node->IdText, out node->Id))
                {
                    error = $"Node {myIdx} 'id' must be a string.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "name"u8))
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    node->Name = ReadFixedString64(ref reader);
                }
                else if (reader.TokenType != JsonTokenType.Null)
                {
                    error = $"Node {myIdx} 'name' must be a string.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "parentIndex"u8) || NameEqualsIgnoreCase(prop, "parent"u8))
            {
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int parentIdx))
                {
                    error = $"Node {myIdx} 'parentIndex' must be an integer.";
                    return false;
                }

                node->ParentIndex = parentIdx;
            }
            else if (NameEqualsIgnoreCase(prop, "kind"u8))
            {
                if (!TryParseNodeKind(ref reader, out UiNodeKind kind))
                {
                    error = $"Node {myIdx} has invalid 'kind'.";
                    return false;
                }

                node->Kind = kind;
            }
            else if (NameEqualsIgnoreCase(prop, "visible"u8))
            {
                if (!TryReadByteBool(ref reader, out byte visible))
                {
                    error = $"Node {myIdx} 'visible' must be a boolean or 0/1.";
                    return false;
                }

                node->Visible = visible;
            }
            else if (NameEqualsIgnoreCase(prop, "text"u8))
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    node->Text = ReadFixedString256(ref reader);
                }
                else if (reader.TokenType != JsonTokenType.Null)
                {
                    error = $"Node {myIdx} 'text' must be a string.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "atlasRegion"u8) || NameEqualsIgnoreCase(prop, "atlasRegionName"u8))
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    node->AtlasRegionName = ReadFixedString256(ref reader);
                }
                else if (reader.TokenType != JsonTokenType.Null)
                {
                    error = $"Node {myIdx} 'atlasRegion' must be a string.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "font"u8) || NameEqualsIgnoreCase(prop, "fontName"u8))
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    node->FontName = ReadFixedString256(ref reader);
                }
                else if (reader.TokenType != JsonTokenType.Null)
                {
                    error = $"Node {myIdx} 'font' must be a string.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "shader"u8) || NameEqualsIgnoreCase(prop, "shaderName"u8))
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    node->ShaderName = ReadFixedString256(ref reader);
                }
                else if (reader.TokenType != JsonTokenType.Null)
                {
                    error = $"Node {myIdx} 'shader' must be a string.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "textShader"u8) || NameEqualsIgnoreCase(prop, "textShaderName"u8))
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    node->TextShaderName = ReadFixedString256(ref reader);
                }
                else if (reader.TokenType != JsonTokenType.Null)
                {
                    error = $"Node {myIdx} 'textShader' must be a string.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "min"u8) || NameEqualsIgnoreCase(prop, "minValue"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out float minV))
                {
                    error = $"Node {myIdx} 'min' must be a finite number.";
                    return false;
                }

                node->MinValue = minV;
            }
            else if (NameEqualsIgnoreCase(prop, "max"u8) || NameEqualsIgnoreCase(prop, "maxValue"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out float maxV))
                {
                    error = $"Node {myIdx} 'max' must be a finite number.";
                    return false;
                }

                node->MaxValue = maxV;
            }
            else if (NameEqualsIgnoreCase(prop, "defaultFloat"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out float defFloat))
                {
                    error = $"Node {myIdx} 'defaultFloat' must be a finite number.";
                    return false;
                }

                node->DefaultFloat = defFloat;
            }
            else if (NameEqualsIgnoreCase(prop, "defaultBool"u8))
            {
                if (!TryReadByteBool(ref reader, out byte defBool))
                {
                    error = $"Node {myIdx} 'defaultBool' must be a boolean or 0/1.";
                    return false;
                }

                node->DefaultBool = defBool;
            }
            else if (NameEqualsIgnoreCase(prop, "style"u8))
            {
                if (reader.TokenType == JsonTokenType.Null)
                {
                    continue;
                }

                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    error = $"Node {myIdx} 'style' must be an object.";
                    return false;
                }

                if (!ParseStyleObject(ref reader, ref node->Style, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "children"u8))
            {
                if (reader.TokenType == JsonTokenType.Null)
                {
                    continue;
                }

                if (reader.TokenType != JsonTokenType.StartArray)
                {
                    error = $"Node {myIdx} 'children' must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (!ParseNodeSubtree(ref reader, nodes, capacity, ref writeIndex, myIdx, depth + 1, out error))
                    {
                        return false;
                    }
                }
            }
            else
            {
                reader.Skip();
            }
        }

        error = $"Unterminated UI layout node {myIdx}.";
        return false;
    }

    private static bool ParseStyleObject(ref Utf8JsonReader reader, ref UiStyle style, out string error)
    {
        error = string.Empty;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token inside 'style' object.";
                return false;
            }

            ReadOnlySpan<byte> prop = reader.ValueSpan;
            if (!reader.Read())
            {
                error = "Unexpected end of JSON inside 'style' object.";
                return false;
            }

            if (NameEqualsIgnoreCase(prop, "direction"u8))
            {
                if (!TryParseDirection(ref reader, out style.Direction))
                {
                    error = "Invalid 'style.direction' value.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "width"u8))
            {
                if (!TryParseUiSize(ref reader, out style.Width, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "height"u8))
            {
                if (!TryParseUiSize(ref reader, out style.Height, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "padding"u8))
            {
                if (!TryParseUiEdges(ref reader, out style.Padding, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "gap"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out style.Gap))
                {
                    error = "'style.gap' must be a finite number.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "crossGap"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out style.CrossGap))
                {
                    error = "'style.crossGap' must be a finite number.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "alignItems"u8))
            {
                if (!TryParseAlign(ref reader, out style.AlignItems))
                {
                    error = "Invalid 'style.alignItems' value.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "justifyContent"u8))
            {
                if (!TryParseJustify(ref reader, out style.JustifyContent))
                {
                    error = "Invalid 'style.justifyContent' value.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "anchor"u8))
            {
                if (!TryParseAnchor(ref reader, out style.Anchor))
                {
                    error = "Invalid 'style.anchor' value.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "anchorOffset"u8))
            {
                if (!TryParseVec2(ref reader, out style.AnchorOffset, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "sliceScale"u8))
            {
                if (reader.TokenType == JsonTokenType.Null)
                {
                    style.SliceScale = 1f;
                }
                else if (!TryReadFiniteFloat(ref reader, out style.SliceScale))
                {
                    error = "'style.sliceScale' must be a finite number.";
                    return false;
                }
                else if (style.SliceScale <= 0f)
                {
                    style.SliceScale = 1f;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "backgroundColor"u8))
            {
                if (!TryParseColorF(ref reader, out style.BackgroundColor, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "hoverColor"u8))
            {
                if (!TryParseColorF(ref reader, out style.HoverColor, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "pressedColor"u8))
            {
                if (!TryParseColorF(ref reader, out style.PressedColor, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "focusedBorderColor"u8))
            {
                if (!TryParseColorF(ref reader, out style.FocusedBorderColor, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "accentColor"u8))
            {
                if (!TryParseColorF(ref reader, out style.AccentColor, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "textColor"u8))
            {
                if (!TryParseColorF(ref reader, out style.TextColor, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "disabledColor"u8))
            {
                if (!TryParseColorF(ref reader, out style.DisabledColor, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "fontScale"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out style.FontScale))
                {
                    error = "'style.fontScale' must be a finite number.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "lineSpacing"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out style.LineSpacing))
                {
                    error = "'style.lineSpacing' must be a finite number.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "textAlignH"u8))
            {
                if (!TryParseTextAlignH(ref reader, out style.TextAlignH))
                {
                    error = "Invalid 'style.textAlignH' value.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "textAlignV"u8))
            {
                if (!TryParseTextAlignV(ref reader, out style.TextAlignV))
                {
                    error = "Invalid 'style.textAlignV' value.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "richTextEnabled"u8))
            {
                if (!TryReadByteBool(ref reader, out style.RichTextEnabled))
                {
                    error = "'style.richTextEnabled' must be a boolean or 0/1.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "wrapText"u8))
            {
                if (!TryReadByteBool(ref reader, out style.WrapText))
                {
                    error = "'style.wrapText' must be a boolean or 0/1.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "clipChildren"u8))
            {
                if (!TryReadByteBool(ref reader, out style.ClipChildren))
                {
                    error = "'style.clipChildren' must be a boolean or 0/1.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "blockPointer"u8))
            {
                if (!TryReadByteBool(ref reader, out style.BlockPointer))
                {
                    error = "'style.blockPointer' must be a boolean or 0/1.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "disabled"u8))
            {
                if (!TryReadByteBool(ref reader, out style.Disabled))
                {
                    error = "'style.disabled' must be a boolean or 0/1.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "shaderParams"u8))
            {
                if (!TryParseVec4(ref reader, out style.ShaderParams, out error))
                {
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "blendMode"u8))
            {
                if (!TryParseBlendMode(ref reader, out style.BlendMode))
                {
                    error = "Invalid 'style.blendMode' value (expected AlphaBlend, AlphaCutout, or Additive).";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "autoSize"u8) || NameEqualsIgnoreCase(prop, "textAutoSize"u8))
            {
                if (!TryParseTextAutoSizeMode(ref reader, out style.TextAutoSize))
                {
                    error = "Invalid 'style.autoSize' value (expected None, ShrinkToFit, BestFit, or 0..2).";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "overflow"u8) || NameEqualsIgnoreCase(prop, "textOverflow"u8))
            {
                if (!TryParseTextOverflowMode(ref reader, out style.TextOverflow))
                {
                    error = "Invalid 'style.overflow' value (expected Overflow, Ellipsis, or 0..1).";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "minFontScale"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out float minSc) || minSc < 0f)
                {
                    error = "'style.minFontScale' must be a finite number >= 0.";
                    return false;
                }

                style.MinFontScale = minSc;
            }
            else if (NameEqualsIgnoreCase(prop, "maxFontScale"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out float maxSc) || maxSc < 0f)
                {
                    error = "'style.maxFontScale' must be a finite number >= 0.";
                    return false;
                }

                style.MaxFontScale = maxSc;
            }
            else if (NameEqualsIgnoreCase(prop, "maxLines"u8))
            {
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int maxL) || maxL < 0)
                {
                    error = "'style.maxLines' must be an integer >= 0.";
                    return false;
                }

                style.MaxLines = maxL;
            }
            else if (NameEqualsIgnoreCase(prop, "multiline"u8))
            {
                if (!TryReadByteBool(ref reader, out style.Multiline))
                {
                    error = "'style.multiline' must be a boolean or 0/1.";
                    return false;
                }
            }
            else
            {
                reader.Skip();
            }
        }

        error = "Unterminated 'style' object.";
        return false;
    }

    private static bool ValidateHierarchy(UiLayoutNodeData* nodes, int nodeCount, out string error)
    {
        error = string.Empty;
        for (int i = 0; i < nodeCount; i++)
        {
            int depth = 0;
            int cursor = nodes[i].ParentIndex;
            while (cursor != -1)
            {
                if (cursor < 0 || cursor >= nodeCount || cursor == i)
                {
                    error = $"UI layout node {i} has invalid ParentIndex {cursor}.";
                    return false;
                }

                depth++;
                if (depth >= MaxTreeDepth)
                {
                    error = $"UI layout node {i} forms a parent cycle or exceeds max nesting depth ({MaxTreeDepth}).";
                    return false;
                }

                cursor = nodes[cursor].ParentIndex;
            }
        }

        return true;
    }

    private static bool TryParseUiSize(ref Utf8JsonReader reader, out UiSize size, out string error)
    {
        error = string.Empty;
        size = UiSize.Fit();

        if (reader.TokenType == JsonTokenType.Number)
        {
            if (!TryReadFiniteFloat(ref reader, out float px))
            {
                error = "Size numeric shorthand must be finite.";
                return false;
            }

            size = UiSize.Fixed(px);
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> utf8 = reader.ValueSpan;
            if (NameEqualsIgnoreCase(utf8, "fit"u8))
            {
                size = UiSize.Fit();
                return true;
            }

            if (NameEqualsIgnoreCase(utf8, "grow"u8))
            {
                size = UiSize.Grow();
                return true;
            }

            string? str = reader.GetString();
            if (!string.IsNullOrWhiteSpace(str))
            {
                ReadOnlySpan<char> trimmed = str.AsSpan().Trim();
                if (trimmed.EndsWith("%", StringComparison.Ordinal) &&
                    float.TryParse(trimmed.Slice(0, trimmed.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out float pct) &&
                    float.IsFinite(pct))
                {
                    size = UiSize.Percent(pct * 0.01f);
                    return true;
                }

                if (trimmed.EndsWith("px", StringComparison.OrdinalIgnoreCase) &&
                    float.TryParse(trimmed.Slice(0, trimmed.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out float pxVal) &&
                    float.IsFinite(pxVal))
                {
                    size = UiSize.Fixed(pxVal);
                    return true;
                }
            }

            error = "Invalid string shorthand for UiSize.";
            return false;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            error = "UiSize must be an object, number, or string shorthand.";
            return false;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token inside UiSize object.";
                return false;
            }

            ReadOnlySpan<byte> prop = reader.ValueSpan;
            if (!reader.Read())
            {
                error = "Unexpected end of JSON inside UiSize object.";
                return false;
            }

            if (NameEqualsIgnoreCase(prop, "mode"u8))
            {
                if (!TryParseSizingMode(ref reader, out size.Mode))
                {
                    error = "Invalid UiSize 'mode'.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "value"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out size.Value))
                {
                    error = "UiSize 'value' must be a finite number.";
                    return false;
                }
            }
            else
            {
                reader.Skip();
            }
        }

        error = "Unterminated UiSize object.";
        return false;
    }

    private static bool TryParseUiEdges(ref Utf8JsonReader reader, out UiEdges edges, out string error)
    {
        error = string.Empty;
        edges = default;

        if (reader.TokenType == JsonTokenType.Number)
        {
            if (!TryReadFiniteFloat(ref reader, out float all))
            {
                error = "Padding numeric shorthand must be finite.";
                return false;
            }

            edges = UiEdges.All(all);
            return true;
        }

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            float* vals = stackalloc float[4];
            int count = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (count >= 4 || !TryReadFiniteFloat(ref reader, out vals[count]))
                {
                    error = "Padding array must contain 1, 2, or 4 finite numbers.";
                    return false;
                }

                count++;
            }

            if (count == 1)
            {
                edges = UiEdges.All(vals[0]);
                return true;
            }

            if (count == 2)
            {
                edges = UiEdges.Symmetric(vals[0], vals[1]);
                return true;
            }

            if (count == 4)
            {
                edges = UiEdges.Create(vals[0], vals[1], vals[2], vals[3]);
                return true;
            }

            error = "Padding array must contain 1, 2, or 4 finite numbers.";
            return false;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Padding must be an object, number, or array.";
            return false;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token inside padding object.";
                return false;
            }

            ReadOnlySpan<byte> prop = reader.ValueSpan;
            if (!reader.Read())
            {
                error = "Unexpected end of JSON inside padding object.";
                return false;
            }

            if (NameEqualsIgnoreCase(prop, "left"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out edges.Left))
                {
                    error = "Padding 'left' must be finite.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "bottom"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out edges.Bottom))
                {
                    error = "Padding 'bottom' must be finite.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "right"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out edges.Right))
                {
                    error = "Padding 'right' must be finite.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "top"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out edges.Top))
                {
                    error = "Padding 'top' must be finite.";
                    return false;
                }
            }
            else
            {
                reader.Skip();
            }
        }

        error = "Unterminated padding object.";
        return false;
    }

    private static bool TryParseVec2(ref Utf8JsonReader reader, out Vec2 vec, out string error)
    {
        error = string.Empty;
        vec = Vec2.Zero;

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            float* vals = stackalloc float[2];
            int count = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (count >= 2 || !TryReadFiniteFloat(ref reader, out vals[count]))
                {
                    error = "Vec2 array must contain 2 finite numbers.";
                    return false;
                }

                count++;
            }

            if (count != 2)
            {
                error = "Vec2 array must contain exactly 2 numbers.";
                return false;
            }

            vec = new Vec2(vals[0], vals[1]);
            return true;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Vec2 must be a 2-element array or {x, y} object.";
            return false;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token inside Vec2 object.";
                return false;
            }

            ReadOnlySpan<byte> prop = reader.ValueSpan;
            if (!reader.Read())
            {
                error = "Unexpected end of JSON inside Vec2 object.";
                return false;
            }

            if (NameEqualsIgnoreCase(prop, "x"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out vec.X))
                {
                    error = "Vec2 'x' must be finite.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "y"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out vec.Y))
                {
                    error = "Vec2 'y' must be finite.";
                    return false;
                }
            }
            else
            {
                reader.Skip();
            }
        }

        error = "Unterminated Vec2 object.";
        return false;
    }

    private static bool TryParseVec4(ref Utf8JsonReader reader, out Vec4 vec, out string error)
    {
        error = string.Empty;
        vec = Vec4.Zero;

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            error = "'style.shaderParams' must be a 4-element array of finite numbers.";
            return false;
        }

        float* vals = stackalloc float[4];
        int count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (count >= 4 || !TryReadFiniteFloat(ref reader, out vals[count]))
            {
                error = "'style.shaderParams' must contain exactly 4 finite numbers.";
                return false;
            }

            count++;
        }

        if (count != 4)
        {
            error = "'style.shaderParams' must contain exactly 4 finite numbers.";
            return false;
        }

        vec = new Vec4(vals[0], vals[1], vals[2], vals[3]);
        return true;
    }

    private static bool TryParseBlendMode(ref Utf8JsonReader reader, out SpriteBlendMode mode)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int raw) && raw >= 0 && raw <= (int)SpriteBlendMode.Additive)
        {
            mode = (SpriteBlendMode)raw;
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> v = reader.ValueSpan;
            if (NameEqualsIgnoreCase(v, "alphablend"u8) || NameEqualsIgnoreCase(v, "alpha_blend"u8))
            {
                mode = SpriteBlendMode.AlphaBlend;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "alphacutout"u8) || NameEqualsIgnoreCase(v, "alpha_cutout"u8))
            {
                mode = SpriteBlendMode.AlphaCutout;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "additive"u8))
            {
                mode = SpriteBlendMode.Additive;
                return true;
            }
        }

        mode = SpriteBlendMode.AlphaBlend;
        return false;
    }

    private static bool TryParseTextAutoSizeMode(ref Utf8JsonReader reader, out TextAutoSizeMode mode)
    {
        if (reader.TokenType == JsonTokenType.Number &&
            reader.TryGetInt32(out int raw) &&
            raw >= 0 &&
            raw <= (int)TextAutoSizeMode.BestFit)
        {
            mode = (TextAutoSizeMode)raw;
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> v = reader.ValueSpan;
            if (NameEqualsIgnoreCase(v, "none"u8))
            {
                mode = TextAutoSizeMode.None;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "shrinktofit"u8) || NameEqualsIgnoreCase(v, "shrink_to_fit"u8) || NameEqualsIgnoreCase(v, "shrink"u8))
            {
                mode = TextAutoSizeMode.ShrinkToFit;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "bestfit"u8) || NameEqualsIgnoreCase(v, "best_fit"u8))
            {
                mode = TextAutoSizeMode.BestFit;
                return true;
            }
        }

        mode = TextAutoSizeMode.None;
        return false;
    }

    private static bool TryParseTextOverflowMode(ref Utf8JsonReader reader, out TextOverflowMode mode)
    {
        if (reader.TokenType == JsonTokenType.Number &&
            reader.TryGetInt32(out int raw) &&
            raw >= 0 &&
            raw <= (int)TextOverflowMode.Ellipsis)
        {
            mode = (TextOverflowMode)raw;
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> v = reader.ValueSpan;
            if (NameEqualsIgnoreCase(v, "overflow"u8))
            {
                mode = TextOverflowMode.Overflow;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "ellipsis"u8))
            {
                mode = TextOverflowMode.Ellipsis;
                return true;
            }
        }

        mode = TextOverflowMode.Overflow;
        return false;
    }

    private static bool TryParseColorF(ref Utf8JsonReader reader, out ColorF color, out string error)
    {
        error = string.Empty;
        color = ColorF.Transparent;

        if (reader.TokenType == JsonTokenType.String)
        {
            if (!TryParseHexColor(reader.ValueSpan, out color))
            {
                error = "Invalid hex color string (expected #RGB, #RGBA, #RRGGBB, or #RRGGBBAA).";
                return false;
            }

            return true;
        }

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            float* vals = stackalloc float[4];
            vals[3] = 1f;
            int count = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (count >= 4 || !TryReadFiniteFloat(ref reader, out vals[count]))
                {
                    error = "Color array must contain 3 or 4 finite numbers.";
                    return false;
                }

                count++;
            }

            if (count != 3 && count != 4)
            {
                error = "Color array must contain 3 or 4 numbers.";
                return false;
            }

            color = new ColorF(vals[0], vals[1], vals[2], vals[3]);
            return true;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Color must be a [r,g,b,a] array, {r,g,b,a} object, or #RRGGBB[AA] string.";
            return false;
        }

        color.A = 1f;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return true;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token inside color object.";
                return false;
            }

            ReadOnlySpan<byte> prop = reader.ValueSpan;
            if (!reader.Read())
            {
                error = "Unexpected end of JSON inside color object.";
                return false;
            }

            if (NameEqualsIgnoreCase(prop, "r"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out color.R))
                {
                    error = "Color 'r' must be finite.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "g"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out color.G))
                {
                    error = "Color 'g' must be finite.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "b"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out color.B))
                {
                    error = "Color 'b' must be finite.";
                    return false;
                }
            }
            else if (NameEqualsIgnoreCase(prop, "a"u8))
            {
                if (!TryReadFiniteFloat(ref reader, out color.A))
                {
                    error = "Color 'a' must be finite.";
                    return false;
                }
            }
            else
            {
                reader.Skip();
            }
        }

        error = "Unterminated color object.";
        return false;
    }

    private static bool TryParseHexColor(ReadOnlySpan<byte> utf8, out ColorF color)
    {
        color = default;
        if (utf8.Length < 4 || utf8[0] != (byte)'#')
        {
            return false;
        }

        ReadOnlySpan<byte> hex = utf8.Slice(1);
        if (hex.Length == 3 || hex.Length == 4)
        {
            if (!TryHexNibble(hex[0], out int r) ||
                !TryHexNibble(hex[1], out int g) ||
                !TryHexNibble(hex[2], out int b))
            {
                return false;
            }

            int a = 15;
            if (hex.Length == 4 && !TryHexNibble(hex[3], out a))
            {
                return false;
            }

            color = new ColorF(r / 15f, g / 15f, b / 15f, a / 15f);
            return true;
        }

        if (hex.Length == 6 || hex.Length == 8)
        {
            if (!TryHexByte(hex[0], hex[1], out int r) ||
                !TryHexByte(hex[2], hex[3], out int g) ||
                !TryHexByte(hex[4], hex[5], out int b))
            {
                return false;
            }

            int a = 255;
            if (hex.Length == 8 && !TryHexByte(hex[6], hex[7], out a))
            {
                return false;
            }

            color = new ColorF(r / 255f, g / 255f, b / 255f, a / 255f);
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryHexNibble(byte ch, out int value)
    {
        if (ch >= (byte)'0' && ch <= (byte)'9')
        {
            value = ch - (byte)'0';
            return true;
        }

        if (ch >= (byte)'a' && ch <= (byte)'f')
        {
            value = 10 + (ch - (byte)'a');
            return true;
        }

        if (ch >= (byte)'A' && ch <= (byte)'F')
        {
            value = 10 + (ch - (byte)'A');
            return true;
        }

        value = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryHexByte(byte hi, byte lo, out int value)
    {
        if (!TryHexNibble(hi, out int h) || !TryHexNibble(lo, out int l))
        {
            value = 0;
            return false;
        }

        value = (h << 4) | l;
        return true;
    }

    private static bool TryReadFiniteFloat(ref Utf8JsonReader reader, out float value)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetSingle(out value) && float.IsFinite(value))
        {
            return true;
        }

        value = 0f;
        return false;
    }

    private static bool TryReadByteBool(ref Utf8JsonReader reader, out byte value)
    {
        if (reader.TokenType == JsonTokenType.True)
        {
            value = 1;
            return true;
        }

        if (reader.TokenType == JsonTokenType.False)
        {
            value = 0;
            return true;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int num) && (num == 0 || num == 1))
        {
            value = (byte)num;
            return true;
        }

        value = 0;
        return false;
    }

    private static FixedString64 ReadFixedString64(ref Utf8JsonReader reader)
    {
        if (!reader.HasValueSequence && !reader.ValueIsEscaped)
        {
            return FixedString64.FromUtf8(reader.ValueSpan);
        }

        string? decoded = reader.GetString();
        return string.IsNullOrEmpty(decoded) ? default : FixedString64.From(decoded.AsSpan());
    }

    private static FixedString256 ReadFixedString256(ref Utf8JsonReader reader)
    {
        if (!reader.HasValueSequence && !reader.ValueIsEscaped)
        {
            return FixedString256.FromUtf8(reader.ValueSpan);
        }

        string? decoded = reader.GetString();
        return string.IsNullOrEmpty(decoded) ? default : FixedString256.From(decoded.AsSpan());
    }

    private static bool TryParseNodeKind(ref Utf8JsonReader reader, out UiNodeKind kind)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int raw) && raw >= 0 && raw <= (int)UiNodeKind.TextInput)
        {
            kind = (UiNodeKind)raw;
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> v = reader.ValueSpan;
            if (NameEqualsIgnoreCase(v, "container"u8) || NameEqualsIgnoreCase(v, "panel"u8))
            {
                kind = UiNodeKind.Container;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "scrollarea"u8) || NameEqualsIgnoreCase(v, "scroll_area"u8))
            {
                kind = UiNodeKind.ScrollArea;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "label"u8))
            {
                kind = UiNodeKind.Label;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "image"u8))
            {
                kind = UiNodeKind.Image;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "button"u8))
            {
                kind = UiNodeKind.Button;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "toggle"u8))
            {
                kind = UiNodeKind.Toggle;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "slider"u8))
            {
                kind = UiNodeKind.Slider;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "progressbar"u8) || NameEqualsIgnoreCase(v, "progress_bar"u8))
            {
                kind = UiNodeKind.ProgressBar;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "textinput"u8) || NameEqualsIgnoreCase(v, "text_input"u8))
            {
                kind = UiNodeKind.TextInput;
                return true;
            }
        }

        kind = UiNodeKind.Container;
        return false;
    }

    private static bool TryParseDirection(ref Utf8JsonReader reader, out UiLayoutDirection dir)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int raw) && raw >= 0 && raw <= (int)UiLayoutDirection.Grid)
        {
            dir = (UiLayoutDirection)raw;
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> v = reader.ValueSpan;
            if (NameEqualsIgnoreCase(v, "column"u8))
            {
                dir = UiLayoutDirection.Column;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "row"u8))
            {
                dir = UiLayoutDirection.Row;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "overlay"u8))
            {
                dir = UiLayoutDirection.Overlay;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "grid"u8))
            {
                dir = UiLayoutDirection.Grid;
                return true;
            }
        }

        dir = UiLayoutDirection.Column;
        return false;
    }

    private static bool TryParseSizingMode(ref Utf8JsonReader reader, out UiSizingMode mode)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int raw) && raw >= 0 && raw <= (int)UiSizingMode.Percent)
        {
            mode = (UiSizingMode)raw;
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> v = reader.ValueSpan;
            if (NameEqualsIgnoreCase(v, "fit"u8))
            {
                mode = UiSizingMode.Fit;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "fixed"u8))
            {
                mode = UiSizingMode.Fixed;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "grow"u8))
            {
                mode = UiSizingMode.Grow;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "percent"u8))
            {
                mode = UiSizingMode.Percent;
                return true;
            }
        }

        mode = UiSizingMode.Fit;
        return false;
    }

    private static bool TryParseAlign(ref Utf8JsonReader reader, out UiAlign align)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int raw) && raw >= 0 && raw <= (int)UiAlign.Stretch)
        {
            align = (UiAlign)raw;
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> v = reader.ValueSpan;
            if (NameEqualsIgnoreCase(v, "start"u8))
            {
                align = UiAlign.Start;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "center"u8))
            {
                align = UiAlign.Center;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "end"u8))
            {
                align = UiAlign.End;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "stretch"u8))
            {
                align = UiAlign.Stretch;
                return true;
            }
        }

        align = UiAlign.Start;
        return false;
    }

    private static bool TryParseJustify(ref Utf8JsonReader reader, out UiJustify justify)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int raw) && raw >= 0 && raw <= (int)UiJustify.SpaceBetween)
        {
            justify = (UiJustify)raw;
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> v = reader.ValueSpan;
            if (NameEqualsIgnoreCase(v, "start"u8))
            {
                justify = UiJustify.Start;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "center"u8))
            {
                justify = UiJustify.Center;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "end"u8))
            {
                justify = UiJustify.End;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "spacebetween"u8) || NameEqualsIgnoreCase(v, "space_between"u8))
            {
                justify = UiJustify.SpaceBetween;
                return true;
            }
        }

        justify = UiJustify.Start;
        return false;
    }

    private static bool TryParseAnchor(ref Utf8JsonReader reader, out UiAnchor anchor)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int raw) && raw >= 0 && raw <= (int)UiAnchor.BottomRight)
        {
            anchor = (UiAnchor)raw;
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> v = reader.ValueSpan;
            if (NameEqualsIgnoreCase(v, "none"u8))
            {
                anchor = UiAnchor.None;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "topleft"u8) || NameEqualsIgnoreCase(v, "top_left"u8))
            {
                anchor = UiAnchor.TopLeft;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "topcenter"u8) || NameEqualsIgnoreCase(v, "top_center"u8))
            {
                anchor = UiAnchor.TopCenter;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "topright"u8) || NameEqualsIgnoreCase(v, "top_right"u8))
            {
                anchor = UiAnchor.TopRight;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "middleleft"u8) || NameEqualsIgnoreCase(v, "middle_left"u8))
            {
                anchor = UiAnchor.MiddleLeft;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "center"u8))
            {
                anchor = UiAnchor.Center;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "middleright"u8) || NameEqualsIgnoreCase(v, "middle_right"u8))
            {
                anchor = UiAnchor.MiddleRight;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "bottomleft"u8) || NameEqualsIgnoreCase(v, "bottom_left"u8))
            {
                anchor = UiAnchor.BottomLeft;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "bottomcenter"u8) || NameEqualsIgnoreCase(v, "bottom_center"u8))
            {
                anchor = UiAnchor.BottomCenter;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "bottomright"u8) || NameEqualsIgnoreCase(v, "bottom_right"u8))
            {
                anchor = UiAnchor.BottomRight;
                return true;
            }
        }

        anchor = UiAnchor.None;
        return false;
    }

    private static bool TryParseTextAlignH(ref Utf8JsonReader reader, out TextAlignmentH align)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int raw) && raw >= 0 && raw <= (int)TextAlignmentH.Right)
        {
            align = (TextAlignmentH)raw;
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> v = reader.ValueSpan;
            if (NameEqualsIgnoreCase(v, "left"u8))
            {
                align = TextAlignmentH.Left;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "center"u8))
            {
                align = TextAlignmentH.Center;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "right"u8))
            {
                align = TextAlignmentH.Right;
                return true;
            }
        }

        align = TextAlignmentH.Left;
        return false;
    }

    private static bool TryParseScaleMode(ref Utf8JsonReader reader, out UiScaleMode mode)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int raw) && raw >= 0 && raw <= (int)UiScaleMode.Shrink)
        {
            mode = (UiScaleMode)raw;
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> v = reader.ValueSpan;
            if (NameEqualsIgnoreCase(v, "constantpixelsize"u8) || NameEqualsIgnoreCase(v, "constant_pixel_size"u8))
            {
                mode = UiScaleMode.ConstantPixelSize;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "expand"u8))
            {
                mode = UiScaleMode.Expand;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "matchwidthorheight"u8) || NameEqualsIgnoreCase(v, "match_width_or_height"u8))
            {
                mode = UiScaleMode.MatchWidthOrHeight;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "shrink"u8))
            {
                mode = UiScaleMode.Shrink;
                return true;
            }
        }

        mode = UiLayoutAsset.DefaultScaleMode;
        return false;
    }

    private static bool TryParseTextAlignV(ref Utf8JsonReader reader, out TextAlignmentV align)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int raw) && raw >= 0 && raw <= (int)TextAlignmentV.Bottom)
        {
            align = (TextAlignmentV)raw;
            return true;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            ReadOnlySpan<byte> v = reader.ValueSpan;
            if (NameEqualsIgnoreCase(v, "top"u8))
            {
                align = TextAlignmentV.Top;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "middle"u8) || NameEqualsIgnoreCase(v, "center"u8))
            {
                align = TextAlignmentV.Middle;
                return true;
            }

            if (NameEqualsIgnoreCase(v, "bottom"u8))
            {
                align = TextAlignmentV.Bottom;
                return true;
            }
        }

        align = TextAlignmentV.Middle;
        return false;
    }

    // =========================================================================
    // INTERNAL JSON SERIALIZATION HELPERS
    // =========================================================================

    private static void WriteStyleObject(Utf8JsonWriter writer, in UiStyle style)
    {
        writer.WriteStartObject("style"u8);
        writer.WriteString("direction"u8, FormatDirection(style.Direction));
        WriteUiSize(writer, "width"u8, style.Width);
        WriteUiSize(writer, "height"u8, style.Height);
        WriteUiEdges(writer, "padding"u8, style.Padding);
        writer.WriteNumber("gap"u8, AuthoringJsonHelper.SafeFloat(style.Gap));
        writer.WriteNumber("crossGap"u8, AuthoringJsonHelper.SafeFloat(style.CrossGap));
        writer.WriteString("alignItems"u8, FormatAlign(style.AlignItems));
        writer.WriteString("justifyContent"u8, FormatJustify(style.JustifyContent));
        writer.WriteString("anchor"u8, FormatAnchor(style.Anchor));
        WriteVec2(writer, "anchorOffset"u8, style.AnchorOffset);
        writer.WriteNumber("sliceScale"u8, AuthoringJsonHelper.SafeFloat(style.SliceScale > 0f ? style.SliceScale : 1f, 1f));
        WriteColorF(writer, "backgroundColor"u8, style.BackgroundColor);
        WriteColorF(writer, "hoverColor"u8, style.HoverColor);
        WriteColorF(writer, "pressedColor"u8, style.PressedColor);
        WriteColorF(writer, "focusedBorderColor"u8, style.FocusedBorderColor);
        WriteColorF(writer, "accentColor"u8, style.AccentColor);
        WriteColorF(writer, "textColor"u8, style.TextColor);
        WriteColorF(writer, "disabledColor"u8, style.DisabledColor);
        writer.WriteNumber("fontScale"u8, AuthoringJsonHelper.SafeFloat(style.FontScale, 1f));
        writer.WriteNumber("lineSpacing"u8, AuthoringJsonHelper.SafeFloat(style.LineSpacing, 1f));
        writer.WriteString("textAlignH"u8, FormatTextAlignH(style.TextAlignH));
        writer.WriteString("textAlignV"u8, FormatTextAlignV(style.TextAlignV));
        writer.WriteBoolean("richTextEnabled"u8, style.RichTextEnabled != 0);
        writer.WriteBoolean("wrapText"u8, style.WrapText != 0);
        writer.WriteBoolean("clipChildren"u8, style.ClipChildren != 0);
        writer.WriteBoolean("blockPointer"u8, style.BlockPointer != 0);
        writer.WriteBoolean("disabled"u8, style.Disabled != 0);
        WriteVec4(writer, "shaderParams"u8, style.ShaderParams);
        SpriteBlendMode safeBlend = (byte)style.BlendMode <= (byte)SpriteBlendMode.Additive
            ? style.BlendMode
            : SpriteBlendMode.AlphaBlend;
        writer.WriteString("blendMode"u8, FormatBlendMode(safeBlend));
        TextAutoSizeMode safeAutoSize = (byte)style.TextAutoSize <= (byte)TextAutoSizeMode.BestFit
            ? style.TextAutoSize
            : TextAutoSizeMode.None;
        TextOverflowMode safeOverflow = (byte)style.TextOverflow <= (byte)TextOverflowMode.Ellipsis
            ? style.TextOverflow
            : TextOverflowMode.Overflow;
        writer.WriteString("autoSize"u8, FormatTextAutoSizeMode(safeAutoSize));
        writer.WriteString("overflow"u8, FormatTextOverflowMode(safeOverflow));
        float safeMinScale = float.IsFinite(style.MinFontScale) && style.MinFontScale > 0f ? style.MinFontScale : 0f;
        float safeMaxScale = float.IsFinite(style.MaxFontScale) && style.MaxFontScale > 0f ? style.MaxFontScale : 0f;
        writer.WriteNumber("minFontScale"u8, safeMinScale);
        writer.WriteNumber("maxFontScale"u8, safeMaxScale);
        writer.WriteNumber("maxLines"u8, style.MaxLines > 0 ? style.MaxLines : 0);
        writer.WriteBoolean("multiline"u8, style.Multiline != 0);
        writer.WriteEndObject();
    }

    private static void WriteUiSize(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, UiSize size)
    {
        writer.WriteStartObject(propertyName);
        writer.WriteString("mode"u8, FormatSizingMode(size.Mode));
        writer.WriteNumber("value"u8, AuthoringJsonHelper.SafeFloat(size.Value));
        writer.WriteEndObject();
    }

    private static void WriteUiEdges(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, UiEdges edges)
    {
        writer.WriteStartObject(propertyName);
        writer.WriteNumber("left"u8, AuthoringJsonHelper.SafeFloat(edges.Left));
        writer.WriteNumber("bottom"u8, AuthoringJsonHelper.SafeFloat(edges.Bottom));
        writer.WriteNumber("right"u8, AuthoringJsonHelper.SafeFloat(edges.Right));
        writer.WriteNumber("top"u8, AuthoringJsonHelper.SafeFloat(edges.Top));
        writer.WriteEndObject();
    }

    private static void WriteVec2(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, Vec2 v)
    {
        writer.WriteStartArray(propertyName);
        writer.WriteNumberValue(AuthoringJsonHelper.SafeFloat(v.X));
        writer.WriteNumberValue(AuthoringJsonHelper.SafeFloat(v.Y));
        writer.WriteEndArray();
    }

    private static void WriteVec4(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, Vec4 v)
    {
        writer.WriteStartArray(propertyName);
        writer.WriteNumberValue(AuthoringJsonHelper.SafeFloat(v.X));
        writer.WriteNumberValue(AuthoringJsonHelper.SafeFloat(v.Y));
        writer.WriteNumberValue(AuthoringJsonHelper.SafeFloat(v.Z));
        writer.WriteNumberValue(AuthoringJsonHelper.SafeFloat(v.W));
        writer.WriteEndArray();
    }

    private static void WriteColorF(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, ColorF c)
    {
        writer.WriteStartArray(propertyName);
        writer.WriteNumberValue(AuthoringJsonHelper.SafeFloat(c.R));
        writer.WriteNumberValue(AuthoringJsonHelper.SafeFloat(c.G));
        writer.WriteNumberValue(AuthoringJsonHelper.SafeFloat(c.B));
        writer.WriteNumberValue(AuthoringJsonHelper.SafeFloat(c.A, 1f));
        writer.WriteEndArray();
    }

    private static ReadOnlySpan<byte> FormatScaleMode(UiScaleMode mode) => mode switch
    {
        UiScaleMode.ConstantPixelSize => "ConstantPixelSize"u8,
        UiScaleMode.Expand => "Expand"u8,
        UiScaleMode.MatchWidthOrHeight => "MatchWidthOrHeight"u8,
        UiScaleMode.Shrink => "Shrink"u8,
        _ => "Expand"u8,
    };

    private static ReadOnlySpan<byte> FormatNodeKind(UiNodeKind kind) => kind switch
    {
        UiNodeKind.Container => "Container"u8,
        UiNodeKind.ScrollArea => "ScrollArea"u8,
        UiNodeKind.Label => "Label"u8,
        UiNodeKind.Image => "Image"u8,
        UiNodeKind.Button => "Button"u8,
        UiNodeKind.Toggle => "Toggle"u8,
        UiNodeKind.Slider => "Slider"u8,
        UiNodeKind.ProgressBar => "ProgressBar"u8,
        UiNodeKind.TextInput => "TextInput"u8,
        _ => "Container"u8,
    };

    private static ReadOnlySpan<byte> FormatDirection(UiLayoutDirection dir) => dir switch
    {
        UiLayoutDirection.Column => "Column"u8,
        UiLayoutDirection.Row => "Row"u8,
        UiLayoutDirection.Overlay => "Overlay"u8,
        UiLayoutDirection.Grid => "Grid"u8,
        _ => "Column"u8,
    };

    private static ReadOnlySpan<byte> FormatSizingMode(UiSizingMode mode) => mode switch
    {
        UiSizingMode.Fit => "Fit"u8,
        UiSizingMode.Fixed => "Fixed"u8,
        UiSizingMode.Grow => "Grow"u8,
        UiSizingMode.Percent => "Percent"u8,
        _ => "Fit"u8,
    };

    private static ReadOnlySpan<byte> FormatAlign(UiAlign align) => align switch
    {
        UiAlign.Start => "Start"u8,
        UiAlign.Center => "Center"u8,
        UiAlign.End => "End"u8,
        UiAlign.Stretch => "Stretch"u8,
        _ => "Start"u8,
    };

    private static ReadOnlySpan<byte> FormatJustify(UiJustify justify) => justify switch
    {
        UiJustify.Start => "Start"u8,
        UiJustify.Center => "Center"u8,
        UiJustify.End => "End"u8,
        UiJustify.SpaceBetween => "SpaceBetween"u8,
        _ => "Start"u8,
    };

    private static ReadOnlySpan<byte> FormatAnchor(UiAnchor anchor) => anchor switch
    {
        UiAnchor.None => "None"u8,
        UiAnchor.TopLeft => "TopLeft"u8,
        UiAnchor.TopCenter => "TopCenter"u8,
        UiAnchor.TopRight => "TopRight"u8,
        UiAnchor.MiddleLeft => "MiddleLeft"u8,
        UiAnchor.Center => "Center"u8,
        UiAnchor.MiddleRight => "MiddleRight"u8,
        UiAnchor.BottomLeft => "BottomLeft"u8,
        UiAnchor.BottomCenter => "BottomCenter"u8,
        UiAnchor.BottomRight => "BottomRight"u8,
        _ => "None"u8,
    };

    private static ReadOnlySpan<byte> FormatTextAlignH(TextAlignmentH align) => align switch
    {
        TextAlignmentH.Left => "Left"u8,
        TextAlignmentH.Center => "Center"u8,
        TextAlignmentH.Right => "Right"u8,
        _ => "Left"u8,
    };

    private static ReadOnlySpan<byte> FormatTextAlignV(TextAlignmentV align) => align switch
    {
        TextAlignmentV.Top => "Top"u8,
        TextAlignmentV.Middle => "Middle"u8,
        TextAlignmentV.Bottom => "Bottom"u8,
        _ => "Middle"u8,
    };

    private static ReadOnlySpan<byte> FormatBlendMode(SpriteBlendMode mode) => mode switch
    {
        SpriteBlendMode.AlphaBlend => "AlphaBlend"u8,
        SpriteBlendMode.AlphaCutout => "AlphaCutout"u8,
        SpriteBlendMode.Additive => "Additive"u8,
        _ => "AlphaBlend"u8,
    };

    private static ReadOnlySpan<byte> FormatTextAutoSizeMode(TextAutoSizeMode mode) => mode switch
    {
        TextAutoSizeMode.None => "None"u8,
        TextAutoSizeMode.ShrinkToFit => "ShrinkToFit"u8,
        TextAutoSizeMode.BestFit => "BestFit"u8,
        _ => "None"u8,
    };

    private static ReadOnlySpan<byte> FormatTextOverflowMode(TextOverflowMode mode) => mode switch
    {
        TextOverflowMode.Overflow => "Overflow"u8,
        TextOverflowMode.Ellipsis => "Ellipsis"u8,
        _ => "Overflow"u8,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NameEqualsIgnoreCase(ReadOnlySpan<byte> utf8, ReadOnlySpan<byte> asciiExpected)
    {
        if (utf8.Length != asciiExpected.Length)
        {
            return false;
        }

        for (int i = 0; i < utf8.Length; i++)
        {
            byte a = utf8[i];
            byte b = asciiExpected[i];
            if (a >= (byte)'A' && a <= (byte)'Z')
            {
                a = (byte)(a + 32);
            }

            if (b >= (byte)'A' && b <= (byte)'Z')
            {
                b = (byte)(b + 32);
            }

            if (a != b)
            {
                return false;
            }
        }

        return true;
    }
}
