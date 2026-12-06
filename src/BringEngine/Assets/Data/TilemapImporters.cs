using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.Collision;

namespace BringEngine.Assets.Data;

[StructLayout(LayoutKind.Sequential)]
public struct TilemapImportOptions
{
    public Fix32 TileSizeWorld;
    public float PixelsPerUnit;
    public FixVec2 Origin;
    public int SolidIntValue;
    public int OneWayIntValue;
    public int SlopeUpRightIntValue;
    public int SlopeUpLeftIntValue;
    public int LevelIndex;
    public uint DefaultLayerMask;

    public static TilemapImportOptions Default => new TilemapImportOptions
    {
        TileSizeWorld = Fix32.Zero,
        PixelsPerUnit = 16f,
        Origin = FixVec2.Zero,
        SolidIntValue = 1,
        OneWayIntValue = 2,
        SlopeUpRightIntValue = 3,
        SlopeUpLeftIntValue = 4,
        LevelIndex = 0,
        DefaultLayerMask = 1u,
    };
}

[StructLayout(LayoutKind.Sequential)]
public struct TileVisualCellData
{
    public const uint FlipHorizontal = 1u;
    public const uint FlipVertical = 2u;
    public const uint FlipDiagonal = 4u;

    public int CellX;
    public int CellY;
    public int TileId;
    public uint FlipFlags;
    public int LayerIndex;
}

/// <summary>
/// Unmanaged imported 2D tilemap (LDtk or Tiled .tmj) backed by a caller-owned <see cref="LinearArena"/>.
/// All cell and world coordinates are converted into Bring Engine's Y-up convention.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct ImportedTilemapData
{
    public FixedString64 Name;
    public TileCollisionGrid Collision;
    public byte HasCollision;
    public int GridWidth;
    public int GridHeight;
    public int TilePixelSize;

    public TileVisualCellData* VisualTiles;
    public int VisualTileCount;
    public LevelMarkerData* Markers;
    public int MarkerCount;
    public LevelPropertyData* Properties;
    public int PropertyCount;
    public LevelColliderData* Colliders;
    public int ColliderCount;
}

/// <summary>
/// Zero-reflection streaming LDtk (.ldtk / .ldtkl) JSON importer into <see cref="ImportedTilemapData"/> and <see cref="TileCollisionGrid"/>.
/// </summary>
public static unsafe class LdtkImporter
{
    private const long MaxGridCells = 16_777_216L;

    private enum LdtkLayerKind : byte
    {
        Unknown = 0,
        IntGrid = 1,
        Tiles = 2,
        AutoLayer = 3,
        Entities = 4,
    }

    public static bool TryLoadFromBytes(
        ReadOnlySpan<byte> jsonUtf8,
        ref LinearArena dstArena,
        in TilemapImportOptions options,
        out ImportedTilemapData map,
        out string error)
    {
        map = default;
        error = string.Empty;

        ReadOnlySpan<byte> span = AuthoringJsonHelper.StripUtf8Bom(jsonUtf8);
        if (span.IsEmpty)
        {
            error = "LDtk JSON is empty.";
            return false;
        }

        if (options.LevelIndex < 0)
        {
            error = $"Invalid LDtk LevelIndex {options.LevelIndex} (must be >= 0).";
            return false;
        }

        ArenaMarker mark = dstArena.SaveMarker();
        try
        {
            if (!TryLocateLevelAndScan(
                span,
                options.LevelIndex,
                out FixedString64 levelName,
                out int pxWid,
                out int pxHei,
                out int gridWidth,
                out int gridHeight,
                out int tilePixelSize,
                out bool hasIntGrid,
                out int visualTileCap,
                out int markerCap,
                out int propertyCap,
                out error))
            {
                return false;
            }

            if (gridWidth <= 0 || gridHeight <= 0 || tilePixelSize <= 0)
            {
                error = $"Invalid LDtk grid dimensions ({gridWidth}x{gridHeight}, tilePixelSize={tilePixelSize}).";
                return false;
            }

            if ((long)gridWidth * gridHeight > MaxGridCells)
            {
                error = $"LDtk grid dimensions {gridWidth}x{gridHeight} exceed maximum supported cell count.";
                return false;
            }

            if (!TilemapImportHelper.TryResolveTileSize(in options, tilePixelSize, out Fix32 tileSize, out error))
            {
                return false;
            }

            ImportedTilemapData result = new ImportedTilemapData
            {
                Name = levelName,
                GridWidth = gridWidth,
                GridHeight = gridHeight,
                TilePixelSize = tilePixelSize,
                HasCollision = 0,
            };

            if (hasIntGrid)
            {
                result.Collision = TileCollisionGrid.Create(ref dstArena, gridWidth, gridHeight, tileSize, options.Origin);
                result.HasCollision = 1;
            }

            result.VisualTiles = visualTileCap > 0 ? dstArena.Alloc<TileVisualCellData>(visualTileCap, 64) : null;
            result.Markers = markerCap > 0 ? dstArena.Alloc<LevelMarkerData>(markerCap, 64) : null;
            result.Properties = propertyCap > 0 ? dstArena.Alloc<LevelPropertyData>(propertyCap, 64) : null;

            float levelPxHei = pxHei > 0 ? (float)pxHei : (float)gridHeight * tilePixelSize;
            float worldPerPixel = tileSize.ToFloat() / tilePixelSize;
            _ = pxWid;

            if (!PopulateLevel(
                span,
                in options,
                ref result,
                visualTileCap,
                markerCap,
                propertyCap,
                levelPxHei,
                worldPerPixel,
                out error))
            {
                dstArena.Rollback(mark);
                map = default;
                return false;
            }

            map = result;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidDataException or OutOfMemoryException or InvalidOperationException)
        {
            dstArena.Rollback(mark);
            map = default;
            error = $"Failed to import LDtk JSON: {ex.Message}";
            return false;
        }
    }

    public static bool TryLoadFromFile(
        string path,
        ref LinearArena dstArena,
        in TilemapImportOptions options,
        out ImportedTilemapData map,
        out string error)
    {
        map = default;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "LDtk file path is null or empty.";
            return false;
        }

        if (!File.Exists(path))
        {
            error = $"LDtk file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return TryLoadFromBytes(bytes, ref dstArena, in options, out map, out error);
        }
        catch (Exception ex)
        {
            error = $"Failed to read LDtk file '{path}': {ex.Message}";
            return false;
        }
    }

    private static bool TryLocateLevelAndScan(
        ReadOnlySpan<byte> span,
        int targetLevelIndex,
        out FixedString64 levelName,
        out int pxWid,
        out int pxHei,
        out int gridWidth,
        out int gridHeight,
        out int tilePixelSize,
        out bool hasIntGrid,
        out int visualTileCap,
        out int markerCap,
        out int propertyCap,
        out string error)
    {
        levelName = default;
        pxWid = 0;
        pxHei = 0;
        gridWidth = 0;
        gridHeight = 0;
        tilePixelSize = 0;
        hasIntGrid = false;
        visualTileCap = 0;
        markerCap = 0;
        propertyCap = 0;
        error = string.Empty;

        var reader = new Utf8JsonReader(span, isFinalBlock: true, state: new JsonReaderState(AuthoringJsonHelper.ReaderOptions));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            error = "LDtk JSON root must be an object.";
            return false;
        }

        int defaultGridSize = 0;
        bool seenLevels = false;
        bool seenLayerInstances = false;
        bool hasLevelsArray = false;
        bool hasDirectLayerInstances = false;
        bool foundTargetLevel = false;

        // First scan root for defaultGridSize and whether this is a project (levels[]) or single-level (.ldtkl)
        Utf8JsonReader metaReader = reader;
        while (metaReader.Read() && metaReader.TokenType != JsonTokenType.EndObject)
        {
            if (metaReader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in LDtk root object.";
                return false;
            }

            if (metaReader.ValueTextEquals("defaultGridSize"u8))
            {
                if (!metaReader.Read() || !AuthoringJsonHelper.TryReadInt32(ref metaReader, out defaultGridSize))
                {
                    error = "Invalid 'defaultGridSize' in LDtk JSON.";
                    return false;
                }
            }
            else if (metaReader.ValueTextEquals("levels"u8))
            {
                if (seenLevels)
                {
                    error = "Duplicate 'levels' property in LDtk JSON.";
                    return false;
                }

                seenLevels = true;
                hasLevelsArray = true;
                if (!metaReader.Read())
                {
                    error = "Unexpected end of LDtk JSON.";
                    return false;
                }

                metaReader.Skip();
            }
            else if (metaReader.ValueTextEquals("layerInstances"u8))
            {
                if (seenLayerInstances)
                {
                    error = "Duplicate 'layerInstances' property in LDtk JSON.";
                    return false;
                }

                seenLayerInstances = true;
                hasDirectLayerInstances = true;
                if (!metaReader.Read())
                {
                    error = "Unexpected end of LDtk JSON.";
                    return false;
                }

                metaReader.Skip();
            }
            else
            {
                if (!metaReader.Read())
                {
                    error = "Unexpected end of LDtk JSON.";
                    return false;
                }

                metaReader.Skip();
            }
        }

        if (!AuthoringJsonHelper.EnsureNoTrailingTokens(ref metaReader, out error))
        {
            return false;
        }

        if (hasLevelsArray)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Unexpected token in LDtk root object.";
                    return false;
                }

                if (reader.ValueTextEquals("levels"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                    {
                        error = "LDtk 'levels' must be an array.";
                        return false;
                    }

                    int idx = 0;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.StartObject)
                        {
                            error = "LDtk level entry must be an object.";
                            return false;
                        }

                        if (idx == targetLevelIndex)
                        {
                            foundTargetLevel = true;
                            if (!ScanLevelObject(
                                ref reader,
                                defaultGridSize,
                                out levelName,
                                out pxWid,
                                out pxHei,
                                out gridWidth,
                                out gridHeight,
                                out tilePixelSize,
                                out hasIntGrid,
                                out visualTileCap,
                                out markerCap,
                                out propertyCap,
                                out error))
                            {
                                return false;
                            }
                        }
                        else
                        {
                            reader.Skip();
                        }

                        idx++;
                    }
                }
                else
                {
                    if (!reader.Read())
                    {
                        error = "Unexpected end of LDtk JSON.";
                        return false;
                    }

                    reader.Skip();
                }
            }

            if (!foundTargetLevel)
            {
                error = $"LDtk LevelIndex {targetLevelIndex} is out of range.";
                return false;
            }

            return true;
        }

        if (hasDirectLayerInstances)
        {
            if (targetLevelIndex != 0)
            {
                error = $"Single-level LDtk file only supports LevelIndex 0 (requested {targetLevelIndex}).";
                return false;
            }

            return ScanLevelObject(
                ref reader,
                defaultGridSize,
                out levelName,
                out pxWid,
                out pxHei,
                out gridWidth,
                out gridHeight,
                out tilePixelSize,
                out hasIntGrid,
                out visualTileCap,
                out markerCap,
                out propertyCap,
                out error);
        }

        error = "LDtk JSON missing 'levels' array and 'layerInstances'.";
        return false;
    }

    private static bool ScanLevelObject(
        ref Utf8JsonReader reader,
        int defaultGridSize,
        out FixedString64 levelName,
        out int pxWid,
        out int pxHei,
        out int gridWidth,
        out int gridHeight,
        out int tilePixelSize,
        out bool hasIntGrid,
        out int visualTileCap,
        out int markerCap,
        out int propertyCap,
        out string error)
    {
        levelName = default;
        pxWid = 0;
        pxHei = 0;
        gridWidth = 0;
        gridHeight = 0;
        tilePixelSize = 0;
        hasIntGrid = false;
        visualTileCap = 0;
        markerCap = 0;
        propertyCap = 0;
        error = string.Empty;

        int fallbackW = 0;
        int fallbackH = 0;
        int fallbackGs = 0;
        bool seenLayerInstances = false;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in LDtk level object.";
                return false;
            }

            if (reader.ValueTextEquals("identifier"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref reader, out levelName, out _))
                {
                    error = "Invalid LDtk level 'identifier'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("pxWid"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out pxWid) || pxWid < 0)
                {
                    error = "Invalid LDtk level 'pxWid'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("pxHei"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out pxHei) || pxHei < 0)
                {
                    error = "Invalid LDtk level 'pxHei'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("layerInstances"u8))
            {
                if (seenLayerInstances)
                {
                    error = "Duplicate 'layerInstances' property in LDtk level object.";
                    return false;
                }

                seenLayerInstances = true;
                if (!reader.Read())
                {
                    error = "Unexpected end of LDtk level.";
                    return false;
                }

                if (reader.TokenType == JsonTokenType.Null)
                {
                    continue;
                }

                if (reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "LDtk 'layerInstances' must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        error = "LDtk layerInstance must be an object.";
                        return false;
                    }

                    if (!ScanLdtkLayer(
                        ref reader,
                        out LdtkLayerKind kind,
                        out int cWid,
                        out int cHei,
                        out int gSize,
                        out int intGridLen,
                        out int tilesInLayer,
                        out int entitiesInLayer,
                        out int fieldsInLayer,
                        out error))
                    {
                        return false;
                    }

                    if (kind == LdtkLayerKind.IntGrid && intGridLen > 0)
                    {
                        if (!hasIntGrid && cWid > 0 && cHei > 0 && gSize > 0)
                        {
                            gridWidth = cWid;
                            gridHeight = cHei;
                            tilePixelSize = gSize;
                        }

                        hasIntGrid = true;
                    }

                    if (fallbackW <= 0 && cWid > 0 && cHei > 0 && gSize > 0)
                    {
                        fallbackW = cWid;
                        fallbackH = cHei;
                        fallbackGs = gSize;
                    }

                    visualTileCap = checked(visualTileCap + tilesInLayer);
                    markerCap = checked(markerCap + entitiesInLayer);
                    propertyCap = checked(propertyCap + fieldsInLayer);
                }
            }
            else
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of LDtk level.";
                    return false;
                }

                reader.Skip();
            }
        }

        if (gridWidth <= 0 || gridHeight <= 0 || tilePixelSize <= 0)
        {
            if (fallbackW > 0 && fallbackH > 0 && fallbackGs > 0)
            {
                gridWidth = fallbackW;
                gridHeight = fallbackH;
                tilePixelSize = fallbackGs;
            }
            else if (pxWid > 0 && pxHei > 0 && defaultGridSize > 0)
            {
                tilePixelSize = defaultGridSize;
                gridWidth = pxWid / defaultGridSize;
                gridHeight = pxHei / defaultGridSize;
            }
        }

        return true;
    }

    private static bool ScanLdtkLayer(
        ref Utf8JsonReader reader,
        out LdtkLayerKind kind,
        out int cWid,
        out int cHei,
        out int gridSize,
        out int intGridLen,
        out int tileCount,
        out int entityCount,
        out int fieldCount,
        out string error)
    {
        kind = LdtkLayerKind.Unknown;
        cWid = 0;
        cHei = 0;
        gridSize = 0;
        intGridLen = 0;
        tileCount = 0;
        entityCount = 0;
        fieldCount = 0;
        error = string.Empty;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in LDtk layerInstance.";
                return false;
            }

            if (reader.ValueTextEquals("__type"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                {
                    error = "Invalid LDtk layer '__type'.";
                    return false;
                }

                kind = ParseLdtkLayerKind(ref reader);
            }
            else if (reader.ValueTextEquals("__cWid"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out cWid) || cWid < 0)
                {
                    error = "Invalid LDtk layer '__cWid'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("__cHei"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out cHei) || cHei < 0)
                {
                    error = "Invalid LDtk layer '__cHei'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("__gridSize"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out gridSize) || gridSize <= 0)
                {
                    error = "Invalid LDtk layer '__gridSize'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("intGridCsv"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "LDtk 'intGridCsv' must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (!AuthoringJsonHelper.TryReadInt32(ref reader, out _))
                    {
                        error = "LDtk 'intGridCsv' contains non-integer value.";
                        return false;
                    }

                    intGridLen++;
                }
            }
            else if (reader.ValueTextEquals("gridTiles"u8) || reader.ValueTextEquals("autoLayerTiles"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "LDtk tile array must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        error = "LDtk tile entry must be an object.";
                        return false;
                    }

                    tileCount++;
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("entityInstances"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "LDtk 'entityInstances' must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        error = "LDtk entityInstance must be an object.";
                        return false;
                    }

                    entityCount++;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName)
                        {
                            error = "Unexpected token in LDtk entityInstance.";
                            return false;
                        }

                        if (reader.ValueTextEquals("fieldInstances"u8))
                        {
                            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                            {
                                error = "LDtk 'fieldInstances' must be an array.";
                                return false;
                            }

                            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                            {
                                if (reader.TokenType != JsonTokenType.StartObject)
                                {
                                    error = "LDtk fieldInstance must be an object.";
                                    return false;
                                }

                                fieldCount++;
                                reader.Skip();
                            }
                        }
                        else
                        {
                            if (!reader.Read())
                            {
                                error = "Unexpected end of LDtk entityInstance.";
                                return false;
                            }

                            reader.Skip();
                        }
                    }
                }
            }
            else
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of LDtk layerInstance.";
                    return false;
                }

                reader.Skip();
            }
        }

        return true;
    }

    private static bool PopulateLevel(
        ReadOnlySpan<byte> span,
        in TilemapImportOptions options,
        ref ImportedTilemapData map,
        int visualTileCap,
        int markerCap,
        int propertyCap,
        float levelPxHei,
        float worldPerPixel,
        out string error)
    {
        error = string.Empty;
        var reader = new Utf8JsonReader(span, isFinalBlock: true, state: new JsonReaderState(AuthoringJsonHelper.ReaderOptions));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            error = "LDtk JSON root must be an object.";
            return false;
        }

        bool hasLevels = false;
        Utf8JsonReader peek = reader;
        while (peek.Read() && peek.TokenType != JsonTokenType.EndObject)
        {
            if (peek.TokenType == JsonTokenType.PropertyName && peek.ValueTextEquals("levels"u8))
            {
                hasLevels = true;
                break;
            }

            if (peek.TokenType == JsonTokenType.PropertyName)
            {
                if (!peek.Read())
                {
                    break;
                }

                peek.Skip();
            }
        }

        if (hasLevels)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Unexpected token in LDtk root object.";
                    return false;
                }

                if (reader.ValueTextEquals("levels"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                    {
                        error = "LDtk 'levels' must be an array.";
                        return false;
                    }

                    int idx = 0;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (idx == options.LevelIndex)
                        {
                            return PopulateLevelObject(
                                ref reader,
                                in options,
                                ref map,
                                visualTileCap,
                                markerCap,
                                propertyCap,
                                levelPxHei,
                                worldPerPixel,
                                out error);
                        }

                        reader.Skip();
                        idx++;
                    }
                }
                else
                {
                    if (!reader.Read())
                    {
                        error = "Unexpected end of LDtk JSON.";
                        return false;
                    }

                    reader.Skip();
                }
            }

            error = $"LDtk LevelIndex {options.LevelIndex} not found.";
            return false;
        }

        return PopulateLevelObject(
            ref reader,
            in options,
            ref map,
            visualTileCap,
            markerCap,
            propertyCap,
            levelPxHei,
            worldPerPixel,
            out error);
    }

    private static bool PopulateLevelObject(
        ref Utf8JsonReader reader,
        in TilemapImportOptions options,
        ref ImportedTilemapData map,
        int visualTileCap,
        int markerCap,
        int propertyCap,
        float levelPxHei,
        float worldPerPixel,
        out string error)
    {
        error = string.Empty;
        uint defaultMask = options.DefaultLayerMask != 0u ? options.DefaultLayerMask : 1u;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in LDtk level object.";
                return false;
            }

            if (reader.ValueTextEquals("layerInstances"u8))
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of LDtk level.";
                    return false;
                }

                if (reader.TokenType == JsonTokenType.Null)
                {
                    continue;
                }

                if (reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "LDtk 'layerInstances' must be an array.";
                    return false;
                }

                int layerIdx = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        error = "LDtk layerInstance must be an object.";
                        return false;
                    }

                    if (!PopulateLdtkLayer(
                        ref reader,
                        layerIdx,
                        in options,
                        defaultMask,
                        ref map,
                        visualTileCap,
                        markerCap,
                        propertyCap,
                        levelPxHei,
                        worldPerPixel,
                        out error))
                    {
                        return false;
                    }

                    layerIdx++;
                }
            }
            else
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of LDtk level.";
                    return false;
                }

                reader.Skip();
            }
        }

        return true;
    }

    private static bool PopulateLdtkLayer(
        ref Utf8JsonReader reader,
        int layerIdx,
        in TilemapImportOptions options,
        uint defaultMask,
        ref ImportedTilemapData map,
        int visualTileCap,
        int markerCap,
        int propertyCap,
        float levelPxHei,
        float worldPerPixel,
        out string error)
    {
        error = string.Empty;

        // Pass A (value-copy of ref struct, 0 alloc): gather layer metadata regardless of JSON property order
        LdtkLayerKind kind = LdtkLayerKind.Unknown;
        int cWid = map.GridWidth;
        int cHei = map.GridHeight;
        int gridSize = map.TilePixelSize;

        Utf8JsonReader metaReader = reader;
        while (metaReader.Read() && metaReader.TokenType != JsonTokenType.EndObject)
        {
            if (metaReader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in LDtk layerInstance.";
                return false;
            }

            if (metaReader.ValueTextEquals("__type"u8))
            {
                if (!metaReader.Read() || metaReader.TokenType != JsonTokenType.String)
                {
                    error = "Invalid LDtk layer '__type'.";
                    return false;
                }

                kind = ParseLdtkLayerKind(ref metaReader);
            }
            else if (metaReader.ValueTextEquals("__cWid"u8))
            {
                if (!metaReader.Read() || !AuthoringJsonHelper.TryReadInt32(ref metaReader, out int w) || w < 0)
                {
                    error = "Invalid LDtk layer '__cWid'.";
                    return false;
                }

                if (w > 0)
                {
                    cWid = w;
                }
            }
            else if (metaReader.ValueTextEquals("__cHei"u8))
            {
                if (!metaReader.Read() || !AuthoringJsonHelper.TryReadInt32(ref metaReader, out int h) || h < 0)
                {
                    error = "Invalid LDtk layer '__cHei'.";
                    return false;
                }

                if (h > 0)
                {
                    cHei = h;
                }
            }
            else if (metaReader.ValueTextEquals("__gridSize"u8))
            {
                if (!metaReader.Read() || !AuthoringJsonHelper.TryReadInt32(ref metaReader, out int gs) || gs <= 0)
                {
                    error = "Invalid LDtk layer '__gridSize'.";
                    return false;
                }

                gridSize = gs;
            }
            else
            {
                if (!metaReader.Read())
                {
                    error = "Unexpected end of LDtk layerInstance.";
                    return false;
                }

                metaReader.Skip();
            }
        }

        // Pass B: populate collision, visual tiles, and entity markers
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in LDtk layerInstance.";
                return false;
            }

            if (reader.ValueTextEquals("intGridCsv"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "LDtk 'intGridCsv' must be an array.";
                    return false;
                }

                int cellIdx = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (!AuthoringJsonHelper.TryReadInt32(ref reader, out int val))
                    {
                        error = "LDtk 'intGridCsv' contains non-integer value.";
                        return false;
                    }

                    if (kind == LdtkLayerKind.IntGrid &&
                        map.HasCollision != 0 &&
                        cWid == map.GridWidth &&
                        cHei == map.GridHeight &&
                        gridSize == map.TilePixelSize &&
                        cWid > 0)
                    {
                        int x = cellIdx % cWid;
                        int topDownY = cellIdx / cWid;
                        if (x >= 0 && x < map.GridWidth && topDownY >= 0 && topDownY < map.GridHeight)
                        {
                            TileCellKind cellKind = TilemapImportHelper.MapIntGridValue(val, in options, fallbackNonZeroSolid: false);
                            if (cellKind != TileCellKind.Empty)
                            {
                                int cellY = (map.GridHeight - 1) - topDownY;
                                TileCollisionSystem.SetCell(ref map.Collision, x, cellY, cellKind, defaultMask);
                            }
                        }
                    }

                    cellIdx++;
                }
            }
            else if (reader.ValueTextEquals("gridTiles"u8) || reader.ValueTextEquals("autoLayerTiles"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "LDtk tile array must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        error = "LDtk tile entry must be an object.";
                        return false;
                    }

                    int pxX = 0;
                    int pxY = 0;
                    int tileId = 0;
                    int flipBits = 0;
                    bool hasPx = false;

                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName)
                        {
                            error = "Unexpected token in LDtk tile object.";
                            return false;
                        }

                        if (reader.ValueTextEquals("px"u8))
                        {
                            if (!reader.Read() || !TryReadIntPair(ref reader, out pxX, out pxY))
                            {
                                error = "Invalid LDtk tile 'px' array.";
                                return false;
                            }

                            hasPx = true;
                        }
                        else if (reader.ValueTextEquals("t"u8))
                        {
                            if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out tileId))
                            {
                                error = "Invalid LDtk tile 't'.";
                                return false;
                            }
                        }
                        else if (reader.ValueTextEquals("f"u8))
                        {
                            if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out flipBits) || flipBits < 0)
                            {
                                error = "Invalid LDtk tile 'f'.";
                                return false;
                            }
                        }
                        else
                        {
                            if (!reader.Read())
                            {
                                error = "Unexpected end of LDtk tile.";
                                return false;
                            }

                            reader.Skip();
                        }
                    }

                    if (hasPx && map.VisualTiles != null && map.VisualTileCount < visualTileCap)
                    {
                        int cellX = TilemapImportHelper.FloorDiv(pxX, gridSize);
                        int topDownY = TilemapImportHelper.FloorDiv(pxY, gridSize);
                        int cellY = (cHei - 1) - topDownY;

                        uint flags = 0u;
                        if ((flipBits & 1) != 0)
                        {
                            flags |= TileVisualCellData.FlipHorizontal;
                        }

                        if ((flipBits & 2) != 0)
                        {
                            flags |= TileVisualCellData.FlipVertical;
                        }

                        map.VisualTiles[map.VisualTileCount++] = new TileVisualCellData
                        {
                            CellX = cellX,
                            CellY = cellY,
                            TileId = tileId,
                            FlipFlags = flags,
                            LayerIndex = layerIdx,
                        };
                    }
                }
            }
            else if (reader.ValueTextEquals("entityInstances"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "LDtk 'entityInstances' must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        error = "LDtk entityInstance must be an object.";
                        return false;
                    }

                    if (!PopulateLdtkEntity(
                        ref reader,
                        in options,
                        ref map,
                        markerCap,
                        propertyCap,
                        levelPxHei,
                        worldPerPixel,
                        out error))
                    {
                        return false;
                    }
                }
            }
            else
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of LDtk layerInstance.";
                    return false;
                }

                reader.Skip();
            }
        }

        return true;
    }

    private static bool PopulateLdtkEntity(
        ref Utf8JsonReader reader,
        in TilemapImportOptions options,
        ref ImportedTilemapData map,
        int markerCap,
        int propertyCap,
        float levelPxHei,
        float worldPerPixel,
        out string error)
    {
        error = string.Empty;

        FixedString64 identText = default;
        StringId identHash = StringId.Empty;
        FixedString64 iidText = default;
        StringId iidHash = StringId.Empty;
        bool hasIid = false;
        float pxX = 0f;
        float pxY = 0f;
        float widthPx = 0f;
        float heightPx = 0f;

        int propStart = map.PropertyCount;
        int propCount = 0;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in LDtk entityInstance.";
                return false;
            }

            if (reader.ValueTextEquals("__identifier"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref reader, out identText, out identHash))
                {
                    error = "Invalid LDtk entity '__identifier'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("iid"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref reader, out iidText, out iidHash))
                {
                    error = "Invalid LDtk entity 'iid'.";
                    return false;
                }

                hasIid = iidHash.IsValid;
            }
            else if (reader.ValueTextEquals("px"u8))
            {
                if (!reader.Read() || !TryReadFloatPair(ref reader, out pxX, out pxY))
                {
                    error = "Invalid LDtk entity 'px'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("width"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out widthPx) || widthPx < 0f)
                {
                    error = "Invalid LDtk entity 'width'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("height"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out heightPx) || heightPx < 0f)
                {
                    error = "Invalid LDtk entity 'height'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("fieldInstances"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "LDtk 'fieldInstances' must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        error = "LDtk fieldInstance must be an object.";
                        return false;
                    }

                    if (!TryReadLdtkFieldInstance(ref reader, out bool hasProp, out LevelPropertyData prop, out error))
                    {
                        return false;
                    }

                    if (hasProp && map.Properties != null && map.PropertyCount < propertyCap)
                    {
                        map.Properties[map.PropertyCount++] = prop;
                        propCount++;
                    }
                }
            }
            else
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of LDtk entityInstance.";
                    return false;
                }

                reader.Skip();
            }
        }

        if (map.Markers != null && map.MarkerCount < markerCap)
        {
            float worldX = options.Origin.X.ToFloat() + pxX * worldPerPixel;
            float worldY = options.Origin.Y.ToFloat() + (levelPxHei - pxY) * worldPerPixel;
            Vec3 scale = (widthPx > 0f && heightPx > 0f)
                ? new Vec3(widthPx * worldPerPixel, heightPx * worldPerPixel, 1f)
                : Vec3.One;

            map.Markers[map.MarkerCount++] = new LevelMarkerData
            {
                Id = hasIid ? iidHash : identHash,
                Name = hasIid ? iidText : identText,
                Kind = identHash,
                KindText = identText,
                Position = new Vec3(worldX, worldY, 0f),
                RotationEulerDeg = Vec3.Zero,
                Scale = scale,
                PropertyStart = propCount > 0 ? propStart : 0,
                PropertyCount = propCount,
            };
        }

        return true;
    }

    private static bool TryReadLdtkFieldInstance(
        ref Utf8JsonReader reader,
        out bool hasProperty,
        out LevelPropertyData prop,
        out string error)
    {
        hasProperty = false;
        prop = default;
        error = string.Empty;

        FixedString64 keyText = default;
        StringId keyHash = StringId.Empty;
        bool typeIsInt = false;
        bool typeIsFloat = false;
        bool typeIsBool = false;
        bool typeIsString = false;

        bool hasBoolVal = false;
        byte boolVal = 0;
        bool hasIntVal = false;
        int intVal = 0;
        bool hasFloatVal = false;
        float floatVal = 0f;
        bool hasStringVal = false;
        FixedString256 strVal = default;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in LDtk fieldInstance.";
                return false;
            }

            if (reader.ValueTextEquals("__identifier"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref reader, out keyText, out keyHash))
                {
                    error = "Invalid LDtk fieldInstance '__identifier'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("__type"u8))
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of LDtk fieldInstance '__type'.";
                    return false;
                }

                if (reader.TokenType == JsonTokenType.String && !reader.ValueIsEscaped && !reader.HasValueSequence)
                {
                    ReadOnlySpan<byte> t = reader.ValueSpan;
                    if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "Int"u8))
                    {
                        typeIsInt = true;
                    }
                    else if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "Float"u8))
                    {
                        typeIsFloat = true;
                    }
                    else if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "Bool"u8))
                    {
                        typeIsBool = true;
                    }
                    else if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "String"u8) || AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "Multilines"u8))
                    {
                        typeIsString = true;
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("__value"u8))
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of LDtk fieldInstance '__value'.";
                    return false;
                }

                if (reader.TokenType == JsonTokenType.True)
                {
                    boolVal = 1;
                    hasBoolVal = true;
                }
                else if (reader.TokenType == JsonTokenType.False)
                {
                    boolVal = 0;
                    hasBoolVal = true;
                }
                else if (reader.TokenType == JsonTokenType.String)
                {
                    if (!AuthoringJsonHelper.TryReadFixedString256(ref reader, out strVal, out _))
                    {
                        error = "Invalid string '__value' in LDtk fieldInstance.";
                        return false;
                    }

                    hasStringVal = true;
                }
                else if (reader.TokenType == JsonTokenType.Number)
                {
                    if (reader.TryGetInt32(out int iv))
                    {
                        intVal = iv;
                        hasIntVal = true;
                        floatVal = iv;
                        hasFloatVal = true;
                    }
                    else if (AuthoringJsonHelper.TryReadFloat(ref reader, out float fv))
                    {
                        floatVal = fv;
                        hasFloatVal = true;
                    }
                    else
                    {
                        error = "Non-finite numeric '__value' in LDtk fieldInstance.";
                        return false;
                    }
                }
                else if (reader.TokenType == JsonTokenType.Null)
                {
                    // Nullable LDtk field — omit cleanly
                }
                else
                {
                    // Complex LDtk field (Array, Point, Tile, EntityRef) — skip safely
                    reader.Skip();
                }
            }
            else
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of LDtk fieldInstance.";
                    return false;
                }

                reader.Skip();
            }
        }

        if (!keyHash.IsValid)
        {
            return true;
        }

        if (hasBoolVal || (typeIsBool && hasIntVal))
        {
            int b = hasBoolVal ? boolVal : (intVal != 0 ? 1 : 0);
            prop = new LevelPropertyData
            {
                Key = keyHash,
                KeyText = keyText,
                Kind = LevelPropertyKind.Bool,
                IntValue = b,
                FloatValue = b,
            };
            hasProperty = true;
        }
        else if (hasStringVal || (typeIsString && hasStringVal))
        {
            prop = new LevelPropertyData
            {
                Key = keyHash,
                KeyText = keyText,
                Kind = LevelPropertyKind.String,
                StringValue = strVal,
            };
            hasProperty = true;
        }
        else if ((typeIsFloat && hasFloatVal) || (!typeIsInt && hasFloatVal && !hasIntVal))
        {
            prop = new LevelPropertyData
            {
                Key = keyHash,
                KeyText = keyText,
                Kind = LevelPropertyKind.Float,
                FloatValue = floatVal,
            };
            hasProperty = true;
        }
        else if (hasIntVal)
        {
            prop = new LevelPropertyData
            {
                Key = keyHash,
                KeyText = keyText,
                Kind = LevelPropertyKind.Int,
                IntValue = intVal,
                FloatValue = intVal,
            };
            hasProperty = true;
        }

        return true;
    }

    private static LdtkLayerKind ParseLdtkLayerKind(ref Utf8JsonReader r)
    {
        if (r.ValueIsEscaped || r.HasValueSequence)
        {
            return LdtkLayerKind.Unknown;
        }

        ReadOnlySpan<byte> s = r.ValueSpan;
        if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "IntGrid"u8))
        {
            return LdtkLayerKind.IntGrid;
        }

        if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Tiles"u8))
        {
            return LdtkLayerKind.Tiles;
        }

        if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "AutoLayer"u8))
        {
            return LdtkLayerKind.AutoLayer;
        }

        if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "Entities"u8))
        {
            return LdtkLayerKind.Entities;
        }

        return LdtkLayerKind.Unknown;
    }

    private static bool TryReadIntPair(ref Utf8JsonReader r, out int a, out int b)
    {
        a = 0;
        b = 0;
        if (r.TokenType != JsonTokenType.StartArray)
        {
            return false;
        }

        if (!r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out a) ||
            !r.Read() || !AuthoringJsonHelper.TryReadInt32(ref r, out b) ||
            !r.Read() || r.TokenType != JsonTokenType.EndArray)
        {
            return false;
        }

        return true;
    }

    private static bool TryReadFloatPair(ref Utf8JsonReader r, out float a, out float b)
    {
        a = 0f;
        b = 0f;
        if (r.TokenType != JsonTokenType.StartArray)
        {
            return false;
        }

        if (!r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out a) ||
            !r.Read() || !AuthoringJsonHelper.TryReadFloat(ref r, out b) ||
            !r.Read() || r.TokenType != JsonTokenType.EndArray)
        {
            return false;
        }

        return true;
    }
}

/// <summary>
/// Zero-reflection streaming Tiled JSON (.tmj) importer into <see cref="ImportedTilemapData"/> and <see cref="TileCollisionGrid"/>.
/// Decodes GID flip bits, converts top-down Y into Bring Engine's Y-up coordinates, builds collision grids, and imports objectgroup markers/colliders/properties.
/// </summary>
public static unsafe class TiledImporter
{
    public const uint GidFlipHorizontal = 0x8000_0000u;
    public const uint GidFlipVertical = 0x4000_0000u;
    public const uint GidFlipDiagonal = 0x2000_0000u;
    public const uint GidFlipMask = 0xF000_0000u;

    private const long MaxGridCells = 16_777_216L;
    private const int MaxGroupDepth = 16;

    private enum TiledLayerKind : byte
    {
        Other = 0,
        TileLayer = 1,
        ObjectGroup = 2,
        Group = 3,
    }

    public static bool TryLoadFromBytes(
        ReadOnlySpan<byte> jsonUtf8,
        ref LinearArena dstArena,
        in TilemapImportOptions options,
        out ImportedTilemapData map,
        out string error)
    {
        map = default;
        error = string.Empty;

        ReadOnlySpan<byte> span = AuthoringJsonHelper.StripUtf8Bom(jsonUtf8);
        if (span.IsEmpty)
        {
            error = "Tiled JSON is empty.";
            return false;
        }

        ArenaMarker mark = dstArena.SaveMarker();
        try
        {
            if (!ScanTiledRoot(
                span,
                out int mapWidth,
                out int mapHeight,
                out int tileWidth,
                out int tileHeight,
                out bool hasDedicatedCollision,
                out int firstTileLayerIndex,
                out int visualTileCap,
                out int markerCap,
                out int colliderCap,
                out int propertyCap,
                out error))
            {
                return false;
            }

            if (mapWidth <= 0 || mapHeight <= 0 || tileWidth <= 0 || tileHeight <= 0)
            {
                error = $"Invalid Tiled map dimensions ({mapWidth}x{mapHeight}, tile={tileWidth}x{tileHeight}).";
                return false;
            }

            if ((long)mapWidth * mapHeight > MaxGridCells)
            {
                error = $"Tiled map dimensions {mapWidth}x{mapHeight} exceed maximum supported cell count.";
                return false;
            }

            if (!TilemapImportHelper.TryResolveTileSize(in options, tileWidth, out Fix32 tileSize, out error))
            {
                return false;
            }

            ImportedTilemapData result = new ImportedTilemapData
            {
                Name = default,
                GridWidth = mapWidth,
                GridHeight = mapHeight,
                TilePixelSize = tileWidth,
                HasCollision = 0,
            };

            if (hasDedicatedCollision || firstTileLayerIndex >= 0)
            {
                result.Collision = TileCollisionGrid.Create(ref dstArena, mapWidth, mapHeight, tileSize, options.Origin);
                result.HasCollision = 1;
            }

            result.VisualTiles = visualTileCap > 0 ? dstArena.Alloc<TileVisualCellData>(visualTileCap, 64) : null;
            result.Markers = markerCap > 0 ? dstArena.Alloc<LevelMarkerData>(markerCap, 64) : null;
            result.Colliders = colliderCap > 0 ? dstArena.Alloc<LevelColliderData>(colliderCap, 64) : null;
            result.Properties = propertyCap > 0 ? dstArena.Alloc<LevelPropertyData>(propertyCap, 64) : null;

            float worldPerPixelX = tileSize.ToFloat() / tileWidth;
            float worldPerPixelY = tileSize.ToFloat() / tileHeight;
            float mapPxHeight = (float)mapHeight * tileHeight;

            if (!PopulateTiledRoot(
                span,
                in options,
                hasDedicatedCollision,
                firstTileLayerIndex,
                worldPerPixelX,
                worldPerPixelY,
                mapPxHeight,
                ref result,
                visualTileCap,
                markerCap,
                colliderCap,
                propertyCap,
                out error))
            {
                dstArena.Rollback(mark);
                map = default;
                return false;
            }

            map = result;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidDataException or OutOfMemoryException or InvalidOperationException)
        {
            dstArena.Rollback(mark);
            map = default;
            error = $"Failed to import Tiled JSON: {ex.Message}";
            return false;
        }
    }

    public static bool TryLoadFromFile(
        string path,
        ref LinearArena dstArena,
        in TilemapImportOptions options,
        out ImportedTilemapData map,
        out string error)
    {
        map = default;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Tiled file path is null or empty.";
            return false;
        }

        if (!File.Exists(path))
        {
            error = $"Tiled file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (!TryLoadFromBytes(bytes, ref dstArena, in options, out map, out error))
            {
                return false;
            }

            if (map.Name.Length == 0)
            {
                string fileName = Path.GetFileNameWithoutExtension(path);
                if (!string.IsNullOrEmpty(fileName))
                {
                    map.Name = FixedString64.From(fileName);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to read Tiled file '{path}': {ex.Message}";
            return false;
        }
    }

    private static bool ScanTiledRoot(
        ReadOnlySpan<byte> span,
        out int mapWidth,
        out int mapHeight,
        out int tileWidth,
        out int tileHeight,
        out bool hasDedicatedCollision,
        out int firstTileLayerIndex,
        out int visualTileCap,
        out int markerCap,
        out int colliderCap,
        out int propertyCap,
        out string error)
    {
        mapWidth = 0;
        mapHeight = 0;
        tileWidth = 0;
        tileHeight = 0;
        hasDedicatedCollision = false;
        firstTileLayerIndex = -1;
        visualTileCap = 0;
        markerCap = 0;
        colliderCap = 0;
        propertyCap = 0;
        error = string.Empty;

        var reader = new Utf8JsonReader(span, isFinalBlock: true, state: new JsonReaderState(AuthoringJsonHelper.ReaderOptions));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Tiled JSON root must be an object.";
            return false;
        }

        // First read scalar root dimensions regardless of property ordering
        Utf8JsonReader metaReader = reader;
        while (metaReader.Read() && metaReader.TokenType != JsonTokenType.EndObject)
        {
            if (metaReader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in Tiled root object.";
                return false;
            }

            if (metaReader.ValueTextEquals("width"u8))
            {
                if (!metaReader.Read() || !AuthoringJsonHelper.TryReadInt32(ref metaReader, out mapWidth))
                {
                    error = "Invalid Tiled root 'width'.";
                    return false;
                }
            }
            else if (metaReader.ValueTextEquals("height"u8))
            {
                if (!metaReader.Read() || !AuthoringJsonHelper.TryReadInt32(ref metaReader, out mapHeight))
                {
                    error = "Invalid Tiled root 'height'.";
                    return false;
                }
            }
            else if (metaReader.ValueTextEquals("tilewidth"u8))
            {
                if (!metaReader.Read() || !AuthoringJsonHelper.TryReadInt32(ref metaReader, out tileWidth))
                {
                    error = "Invalid Tiled root 'tilewidth'.";
                    return false;
                }
            }
            else if (metaReader.ValueTextEquals("tileheight"u8))
            {
                if (!metaReader.Read() || !AuthoringJsonHelper.TryReadInt32(ref metaReader, out tileHeight))
                {
                    error = "Invalid Tiled root 'tileheight'.";
                    return false;
                }
            }
            else if (metaReader.ValueTextEquals("infinite"u8))
            {
                if (!metaReader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref metaReader, out byte infiniteFlag))
                {
                    error = "Invalid Tiled root 'infinite'.";
                    return false;
                }

                if (infiniteFlag != 0)
                {
                    error = "Tiled infinite maps ('infinite': true / chunked layers) are not supported; disable 'Infinite' in Tiled Map Properties and export a finite map.";
                    return false;
                }
            }
            else
            {
                if (!metaReader.Read())
                {
                    error = "Unexpected end of Tiled JSON.";
                    return false;
                }

                metaReader.Skip();
            }
        }

        if (!AuthoringJsonHelper.EnsureNoTrailingTokens(ref metaReader, out error))
        {
            return false;
        }

        int runningLayerIdx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in Tiled root object.";
                return false;
            }

            if (reader.ValueTextEquals("layers"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "Tiled 'layers' must be an array.";
                    return false;
                }

                if (!ScanTiledLayersArray(
                    ref reader,
                    mapWidth,
                    mapHeight,
                    depth: 0,
                    ref runningLayerIdx,
                    ref hasDedicatedCollision,
                    ref firstTileLayerIndex,
                    ref visualTileCap,
                    ref markerCap,
                    ref colliderCap,
                    ref propertyCap,
                    out error))
                {
                    return false;
                }
            }
            else
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of Tiled JSON.";
                    return false;
                }

                reader.Skip();
            }
        }

        return true;
    }

    private static bool ScanTiledLayersArray(
        ref Utf8JsonReader reader,
        int mapWidth,
        int mapHeight,
        int depth,
        ref int runningLayerIdx,
        ref bool hasDedicatedCollision,
        ref int firstTileLayerIndex,
        ref int visualTileCap,
        ref int markerCap,
        ref int colliderCap,
        ref int propertyCap,
        out string error)
    {
        error = string.Empty;
        if (depth > MaxGroupDepth)
        {
            error = "Tiled nested layer group depth exceeds limit.";
            return false;
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                error = "Tiled layer entry must be an object.";
                return false;
            }

            if (!InspectTiledLayerHeader(
                reader,
                mapWidth,
                mapHeight,
                out TiledLayerKind kind,
                out int layerW,
                out int layerH,
                out bool visible,
                out bool isCollisionLayer,
                out _,
                out _,
                out error))
            {
                return false;
            }

            int thisLayerIdx = runningLayerIdx;
            if (kind == TiledLayerKind.TileLayer)
            {
                if (firstTileLayerIndex < 0)
                {
                    firstTileLayerIndex = thisLayerIdx;
                }

                if (isCollisionLayer)
                {
                    hasDedicatedCollision = true;
                }

                runningLayerIdx++;
            }
            else if (kind == TiledLayerKind.ObjectGroup)
            {
                runningLayerIdx++;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Unexpected token in Tiled layer object.";
                    return false;
                }

                if (kind == TiledLayerKind.TileLayer && reader.ValueTextEquals("data"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                    {
                        error = "Tiled tilelayer 'data' must be an uncompressed JSON integer array.";
                        return false;
                    }

                    int dataLen = 0;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (!AuthoringJsonHelper.TryReadUInt32(ref reader, out uint rawGid))
                        {
                            error = "Tiled tilelayer 'data' contains invalid GID value.";
                            return false;
                        }

                        dataLen++;
                        uint tileId = rawGid & ~GidFlipMask;
                        if (visible && tileId != 0u)
                        {
                            visualTileCap = checked(visualTileCap + 1);
                        }
                    }

                    long expected = (long)layerW * layerH;
                    if (expected > 0 && dataLen != expected)
                    {
                        error = $"Tiled tilelayer 'data' length {dataLen} does not match {layerW}x{layerH} ({expected}).";
                        return false;
                    }
                }
                else if (kind == TiledLayerKind.TileLayer && reader.ValueTextEquals("chunks"u8))
                {
                    error = "Tiled chunked tilelayer ('chunks') is not supported; disable 'Infinite' in Tiled Map Properties and export a finite uncompressed 'data' array.";
                    return false;
                }
                else if (kind == TiledLayerKind.ObjectGroup && reader.ValueTextEquals("objects"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                    {
                        error = "Tiled objectgroup 'objects' must be an array.";
                        return false;
                    }

                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.StartObject)
                        {
                            error = "Tiled object entry must be an object.";
                            return false;
                        }

                        markerCap = checked(markerCap + 1);
                        bool isPoint = false;
                        float w = 0f;
                        float h = 0f;

                        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                        {
                            if (reader.TokenType != JsonTokenType.PropertyName)
                            {
                                error = "Unexpected token in Tiled object.";
                                return false;
                            }

                            if (reader.ValueTextEquals("point"u8))
                            {
                                if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out byte pt))
                                {
                                    error = "Invalid Tiled object 'point'.";
                                    return false;
                                }

                                isPoint = pt != 0;
                            }
                            else if (reader.ValueTextEquals("width"u8))
                            {
                                if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out w) || w < 0f)
                                {
                                    error = "Invalid Tiled object 'width'.";
                                    return false;
                                }
                            }
                            else if (reader.ValueTextEquals("height"u8))
                            {
                                if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out h) || h < 0f)
                                {
                                    error = "Invalid Tiled object 'height'.";
                                    return false;
                                }
                            }
                            else if (reader.ValueTextEquals("properties"u8))
                            {
                                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                                {
                                    error = "Tiled object 'properties' must be an array.";
                                    return false;
                                }

                                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                                {
                                    if (reader.TokenType != JsonTokenType.StartObject)
                                    {
                                        error = "Tiled property entry must be an object.";
                                        return false;
                                    }

                                    propertyCap = checked(propertyCap + 1);
                                    reader.Skip();
                                }
                            }
                            else
                            {
                                if (!reader.Read())
                                {
                                    error = "Unexpected end of Tiled object.";
                                    return false;
                                }

                                reader.Skip();
                            }
                        }

                        if (!isPoint && w > 0f && h > 0f)
                        {
                            colliderCap = checked(colliderCap + 1);
                        }
                    }
                }
                else if (kind == TiledLayerKind.Group && reader.ValueTextEquals("layers"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                    {
                        error = "Tiled group 'layers' must be an array.";
                        return false;
                    }

                    if (!ScanTiledLayersArray(
                        ref reader,
                        mapWidth,
                        mapHeight,
                        depth + 1,
                        ref runningLayerIdx,
                        ref hasDedicatedCollision,
                        ref firstTileLayerIndex,
                        ref visualTileCap,
                        ref markerCap,
                        ref colliderCap,
                        ref propertyCap,
                        out error))
                    {
                        return false;
                    }
                }
                else
                {
                    if (!reader.Read())
                    {
                        error = "Unexpected end of Tiled layer.";
                        return false;
                    }

                    reader.Skip();
                }
            }
        }

        return true;
    }

    private static bool PopulateTiledRoot(
        ReadOnlySpan<byte> span,
        in TilemapImportOptions options,
        bool hasDedicatedCollision,
        int firstTileLayerIndex,
        float worldPerPixelX,
        float worldPerPixelY,
        float mapPxHeight,
        ref ImportedTilemapData map,
        int visualTileCap,
        int markerCap,
        int colliderCap,
        int propertyCap,
        out string error)
    {
        error = string.Empty;
        var reader = new Utf8JsonReader(span, isFinalBlock: true, state: new JsonReaderState(AuthoringJsonHelper.ReaderOptions));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            error = "Tiled JSON root must be an object.";
            return false;
        }

        int runningLayerIdx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in Tiled root object.";
                return false;
            }

            if (reader.ValueTextEquals("layers"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "Tiled 'layers' must be an array.";
                    return false;
                }

                if (!PopulateTiledLayersArray(
                    ref reader,
                    in options,
                    hasDedicatedCollision,
                    firstTileLayerIndex,
                    worldPerPixelX,
                    worldPerPixelY,
                    mapPxHeight,
                    depth: 0,
                    ref runningLayerIdx,
                    ref map,
                    visualTileCap,
                    markerCap,
                    colliderCap,
                    propertyCap,
                    out error))
                {
                    return false;
                }
            }
            else
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of Tiled JSON.";
                    return false;
                }

                reader.Skip();
            }
        }

        return true;
    }

    private static bool PopulateTiledLayersArray(
        ref Utf8JsonReader reader,
        in TilemapImportOptions options,
        bool hasDedicatedCollision,
        int firstTileLayerIndex,
        float worldPerPixelX,
        float worldPerPixelY,
        float mapPxHeight,
        int depth,
        ref int runningLayerIdx,
        ref ImportedTilemapData map,
        int visualTileCap,
        int markerCap,
        int colliderCap,
        int propertyCap,
        out string error)
    {
        error = string.Empty;
        if (depth > MaxGroupDepth)
        {
            error = "Tiled nested layer group depth exceeds limit.";
            return false;
        }

        uint defaultMask = options.DefaultLayerMask != 0u ? options.DefaultLayerMask : 1u;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                error = "Tiled layer entry must be an object.";
                return false;
            }

            if (!InspectTiledLayerHeader(
                reader,
                map.GridWidth,
                map.GridHeight,
                out TiledLayerKind kind,
                out int layerW,
                out int layerH,
                out bool visible,
                out bool isCollisionLayer,
                out FixedString64 layerName,
                out bool isTriggerGroup,
                out error))
            {
                return false;
            }

            int thisLayerIdx = runningLayerIdx;
            if (kind == TiledLayerKind.TileLayer || kind == TiledLayerKind.ObjectGroup)
            {
                runningLayerIdx++;
            }

            bool writeCollision = kind == TiledLayerKind.TileLayer &&
                                  map.HasCollision != 0 &&
                                  (hasDedicatedCollision ? isCollisionLayer : (thisLayerIdx == firstTileLayerIndex));

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    error = "Unexpected token in Tiled layer object.";
                    return false;
                }

                if (kind == TiledLayerKind.TileLayer && reader.ValueTextEquals("data"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                    {
                        error = "Tiled tilelayer 'data' must be an array.";
                        return false;
                    }

                    int idx = 0;
                    int effectiveW = layerW > 0 ? layerW : map.GridWidth;
                    int effectiveH = layerH > 0 ? layerH : map.GridHeight;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (!AuthoringJsonHelper.TryReadUInt32(ref reader, out uint rawGid))
                        {
                            error = "Tiled tilelayer 'data' contains invalid GID value.";
                            return false;
                        }

                        int tileId = (int)(rawGid & ~GidFlipMask);
                        if (tileId > 0 && effectiveW > 0)
                        {
                            int x = idx % effectiveW;
                            int topDownY = idx / effectiveW;
                            int cellY = (effectiveH - 1) - topDownY;

                            if (visible && map.VisualTiles != null && map.VisualTileCount < visualTileCap)
                            {
                                uint flipFlags = 0u;
                                if ((rawGid & GidFlipHorizontal) != 0u)
                                {
                                    flipFlags |= TileVisualCellData.FlipHorizontal;
                                }

                                if ((rawGid & GidFlipVertical) != 0u)
                                {
                                    flipFlags |= TileVisualCellData.FlipVertical;
                                }

                                if ((rawGid & GidFlipDiagonal) != 0u)
                                {
                                    flipFlags |= TileVisualCellData.FlipDiagonal;
                                }

                                map.VisualTiles[map.VisualTileCount++] = new TileVisualCellData
                                {
                                    CellX = x,
                                    CellY = cellY,
                                    TileId = tileId,
                                    FlipFlags = flipFlags,
                                    LayerIndex = thisLayerIdx,
                                };
                            }

                            if (writeCollision && x >= 0 && x < map.GridWidth && topDownY >= 0 && topDownY < map.GridHeight)
                            {
                                bool fallbackNonZeroSolid = options.SolidIntValue == 1;
                                TileCellKind cellKind = TilemapImportHelper.MapIntGridValue(tileId, in options, fallbackNonZeroSolid);
                                if (cellKind != TileCellKind.Empty)
                                {
                                    int colY = (map.GridHeight - 1) - topDownY;
                                    TileCollisionSystem.SetCell(ref map.Collision, x, colY, cellKind, defaultMask);
                                }
                            }
                        }

                        idx++;
                    }
                }
                else if (kind == TiledLayerKind.ObjectGroup && reader.ValueTextEquals("objects"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                    {
                        error = "Tiled objectgroup 'objects' must be an array.";
                        return false;
                    }

                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.StartObject)
                        {
                            error = "Tiled object entry must be an object.";
                            return false;
                        }

                        if (!PopulateTiledObject(
                            ref reader,
                            in options,
                            in layerName,
                            isTriggerGroup,
                            defaultMask,
                            worldPerPixelX,
                            worldPerPixelY,
                            mapPxHeight,
                            ref map,
                            markerCap,
                            colliderCap,
                            propertyCap,
                            out error))
                        {
                            return false;
                        }
                    }
                }
                else if (kind == TiledLayerKind.Group && reader.ValueTextEquals("layers"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                    {
                        error = "Tiled group 'layers' must be an array.";
                        return false;
                    }

                    if (!PopulateTiledLayersArray(
                        ref reader,
                        in options,
                        hasDedicatedCollision,
                        firstTileLayerIndex,
                        worldPerPixelX,
                        worldPerPixelY,
                        mapPxHeight,
                        depth + 1,
                        ref runningLayerIdx,
                        ref map,
                        visualTileCap,
                        markerCap,
                        colliderCap,
                        propertyCap,
                        out error))
                    {
                        return false;
                    }
                }
                else
                {
                    if (!reader.Read())
                    {
                        error = "Unexpected end of Tiled layer.";
                        return false;
                    }

                    reader.Skip();
                }
            }
        }

        return true;
    }

    private static bool PopulateTiledObject(
        ref Utf8JsonReader reader,
        in TilemapImportOptions options,
        in FixedString64 groupName,
        bool isTriggerGroup,
        uint defaultMask,
        float worldPerPixelX,
        float worldPerPixelY,
        float mapPxHeight,
        ref ImportedTilemapData map,
        int markerCap,
        int colliderCap,
        int propertyCap,
        out string error)
    {
        error = string.Empty;

        int objId = 0;
        uint objGid = 0u;
        FixedString64 nameText = default;
        StringId nameHash = StringId.Empty;
        FixedString64 kindText = default;
        StringId kindHash = StringId.Empty;
        float x = 0f;
        float y = 0f;
        float w = 0f;
        float h = 0f;
        float rotation = 0f;
        bool isPoint = false;
        bool isEllipse = false;
        bool propTrigger = false;
        bool hasLayerMaskProp = false;
        uint propLayerMask = defaultMask;

        int propStart = map.PropertyCount;
        int propCount = 0;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in Tiled object.";
                return false;
            }

            if (reader.ValueTextEquals("id"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadInt32(ref reader, out objId))
                {
                    error = "Invalid Tiled object 'id'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("gid"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadUInt32(ref reader, out objGid))
                {
                    error = "Invalid Tiled object 'gid'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("name"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref reader, out nameText, out nameHash))
                {
                    error = "Invalid Tiled object 'name'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("type"u8) || reader.ValueTextEquals("class"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref reader, out FixedString64 parsedKind, out StringId parsedHash))
                {
                    error = "Invalid Tiled object 'type'/'class'.";
                    return false;
                }

                if (parsedHash.IsValid)
                {
                    kindText = parsedKind;
                    kindHash = parsedHash;
                }
            }
            else if (reader.ValueTextEquals("x"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out x))
                {
                    error = "Invalid Tiled object 'x'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("y"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out y))
                {
                    error = "Invalid Tiled object 'y'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("width"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out w) || w < 0f)
                {
                    error = "Invalid Tiled object 'width'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("height"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out h) || h < 0f)
                {
                    error = "Invalid Tiled object 'height'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("rotation"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFloat(ref reader, out rotation))
                {
                    error = "Invalid Tiled object 'rotation'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("point"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out byte pt))
                {
                    error = "Invalid Tiled object 'point'.";
                    return false;
                }

                isPoint = pt != 0;
            }
            else if (reader.ValueTextEquals("ellipse"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref reader, out byte el))
                {
                    error = "Invalid Tiled object 'ellipse'.";
                    return false;
                }

                isEllipse = el != 0;
            }
            else if (reader.ValueTextEquals("properties"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                {
                    error = "Tiled object 'properties' must be an array.";
                    return false;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        error = "Tiled property entry must be an object.";
                        return false;
                    }

                    if (!TryReadTiledProperty(ref reader, out bool hasProp, out LevelPropertyData prop, out error))
                    {
                        return false;
                    }

                    if (hasProp)
                    {
                        if (prop.Kind == LevelPropertyKind.Bool && prop.IntValue != 0 && IsTriggerPropertyKey(in prop.KeyText))
                        {
                            propTrigger = true;
                        }
                        else if (prop.Kind == LevelPropertyKind.Int && prop.IntValue > 0 && IsLayerMaskPropertyKey(in prop.KeyText))
                        {
                            propLayerMask = (uint)prop.IntValue;
                            hasLayerMaskProp = true;
                        }

                        if (map.Properties != null && map.PropertyCount < propertyCap)
                        {
                            map.Properties[map.PropertyCount++] = prop;
                            propCount++;
                        }
                    }
                }
            }
            else
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of Tiled object.";
                    return false;
                }

                reader.Skip();
            }
        }

        if (!kindHash.IsValid && groupName.Length > 0)
        {
            kindText = groupName;
            kindHash = groupName.ToStringId();
        }

        StringId finalId = nameHash;
        if (!finalId.IsValid && objId > 0)
        {
            Span<byte> idBuf = stackalloc byte[24];
            idBuf[0] = (byte)'o';
            idBuf[1] = (byte)'b';
            idBuf[2] = (byte)'j';
            idBuf[3] = (byte)'_';
            if (System.Buffers.Text.Utf8Formatter.TryFormat(objId, idBuf.Slice(4), out int written))
            {
                finalId = StringId.HashUtf8(idBuf.Slice(0, 4 + written));
            }
        }

        float originX = options.Origin.X.ToFloat();
        float originY = options.Origin.Y.ToFloat();
        bool hasShape = !isPoint && w > 0f && h > 0f;
        bool isTileObject = objGid != 0u;

        float worldX;
        float worldY;
        Vec3 scale;
        if (hasShape)
        {
            float localCx = w * 0.5f;
            float localCy = isTileObject ? -h * 0.5f : h * 0.5f;
            float cx;
            float cy;
            if (rotation != 0f)
            {
                float rad = rotation * DetMath.Deg2Rad;
                float cosR = DetMath.Cos(rad);
                float sinR = DetMath.Sin(rad);
                cx = x + (localCx * cosR - localCy * sinR);
                cy = y + (localCx * sinR + localCy * cosR);
            }
            else
            {
                cx = x + localCx;
                cy = y + localCy;
            }

            worldX = originX + cx * worldPerPixelX;
            worldY = originY + (mapPxHeight - cy) * worldPerPixelY;
            scale = new Vec3(w * worldPerPixelX, h * worldPerPixelY, 1f);
        }
        else
        {
            worldX = originX + x * worldPerPixelX;
            worldY = originY + (mapPxHeight - y) * worldPerPixelY;
            scale = Vec3.One;
        }

        float rotZ = rotation == 0f ? 0f : -rotation;

        if (map.Markers != null && map.MarkerCount < markerCap)
        {
            map.Markers[map.MarkerCount++] = new LevelMarkerData
            {
                Id = finalId,
                Name = nameText,
                Kind = kindHash,
                KindText = kindText,
                Position = new Vec3(worldX, worldY, 0f),
                RotationEulerDeg = new Vec3(0f, 0f, rotZ),
                Scale = scale,
                PropertyStart = propCount > 0 ? propStart : 0,
                PropertyCount = propCount,
            };
        }

        if (hasShape && map.Colliders != null && map.ColliderCount < colliderCap)
        {
            float halfW = (w * 0.5f) * worldPerPixelX;
            float halfH = (h * 0.5f) * worldPerPixelY;
            bool isTrigger = propTrigger || isTriggerGroup || IsTriggerKind(in kindText);

            map.Colliders[map.ColliderCount++] = new LevelColliderData
            {
                Id = finalId,
                Name = nameText,
                Kind = isEllipse ? LevelColliderKind.Circle2D : LevelColliderKind.Box2D,
                Center = new Vec3(worldX, worldY, 0f),
                HalfExtents = new Vec3(halfW, halfH, 0f),
                Radius = isEllipse ? (halfW + halfH) * 0.5f : 0f,
                LayerMask = hasLayerMaskProp ? propLayerMask : defaultMask,
                IsTrigger = (byte)(isTrigger ? 1 : 0),
            };
        }

        return true;
    }

    private static bool InspectTiledLayerHeader(
        Utf8JsonReader headerReader,
        int defaultWidth,
        int defaultHeight,
        out TiledLayerKind kind,
        out int layerW,
        out int layerH,
        out bool visible,
        out bool isCollisionLayer,
        out FixedString64 layerName,
        out bool isTriggerGroup,
        out string error)
    {
        kind = TiledLayerKind.Other;
        layerW = defaultWidth;
        layerH = defaultHeight;
        visible = true;
        isCollisionLayer = false;
        layerName = default;
        isTriggerGroup = false;
        error = string.Empty;
        bool hasChunks = false;

        while (headerReader.Read() && headerReader.TokenType != JsonTokenType.EndObject)
        {
            if (headerReader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in Tiled layer header.";
                return false;
            }

            if (headerReader.ValueTextEquals("type"u8))
            {
                if (!headerReader.Read() || headerReader.TokenType != JsonTokenType.String)
                {
                    error = "Invalid Tiled layer 'type'.";
                    return false;
                }

                if (!headerReader.ValueIsEscaped && !headerReader.HasValueSequence)
                {
                    ReadOnlySpan<byte> t = headerReader.ValueSpan;
                    if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "tilelayer"u8))
                    {
                        kind = TiledLayerKind.TileLayer;
                    }
                    else if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "objectgroup"u8))
                    {
                        kind = TiledLayerKind.ObjectGroup;
                    }
                    else if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "group"u8))
                    {
                        kind = TiledLayerKind.Group;
                    }
                }
            }
            else if (headerReader.ValueTextEquals("encoding"u8))
            {
                if (!headerReader.Read())
                {
                    error = "Unexpected end of Tiled layer 'encoding'.";
                    return false;
                }

                if (headerReader.TokenType == JsonTokenType.String)
                {
                    bool isAllowed;
                    if (!headerReader.ValueIsEscaped && !headerReader.HasValueSequence)
                    {
                        ReadOnlySpan<byte> encSpan = headerReader.ValueSpan;
                        isAllowed = encSpan.IsEmpty || AuthoringJsonHelper.EqualsAsciiIgnoreCase(encSpan, "csv"u8);
                    }
                    else
                    {
                        string encStr = headerReader.GetString() ?? string.Empty;
                        isAllowed = encStr.Length == 0 || string.Equals(encStr, "csv", StringComparison.OrdinalIgnoreCase);
                    }

                    if (!isAllowed)
                    {
                        error = "Tiled base64/compressed tilelayer encoding is not supported; export uncompressed JSON array 'data'.";
                        return false;
                    }
                }
                else if (headerReader.TokenType != JsonTokenType.Null)
                {
                    error = "Invalid Tiled layer 'encoding'; expected string or null.";
                    return false;
                }
            }
            else if (headerReader.ValueTextEquals("compression"u8))
            {
                if (!headerReader.Read())
                {
                    error = "Unexpected end of Tiled layer 'compression'.";
                    return false;
                }

                if (headerReader.TokenType == JsonTokenType.String)
                {
                    bool isEmpty;
                    if (!headerReader.ValueIsEscaped && !headerReader.HasValueSequence)
                    {
                        isEmpty = headerReader.ValueSpan.IsEmpty;
                    }
                    else
                    {
                        string compStr = headerReader.GetString() ?? string.Empty;
                        isEmpty = compStr.Length == 0;
                    }

                    if (!isEmpty)
                    {
                        error = "Tiled compressed tilelayer ('compression') is not supported; export uncompressed JSON array 'data'.";
                        return false;
                    }
                }
                else if (headerReader.TokenType != JsonTokenType.Null)
                {
                    error = "Invalid Tiled layer 'compression'; expected string or null.";
                    return false;
                }
            }
            else if (headerReader.ValueTextEquals("name"u8))
            {
                if (!headerReader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref headerReader, out layerName, out _))
                {
                    error = "Invalid Tiled layer 'name'.";
                    return false;
                }

                int len = layerName.Length > FixedString64.MaxBytes ? FixedString64.MaxBytes : layerName.Length;
                if (len > 0)
                {
                    fixed (byte* p = layerName.Data)
                    {
                        ReadOnlySpan<byte> ns = new ReadOnlySpan<byte>(p, len);
                        if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(ns, "collision"u8) ||
                            AuthoringJsonHelper.EqualsAsciiIgnoreCase(ns, "colliders"u8) ||
                            AuthoringJsonHelper.EqualsAsciiIgnoreCase(ns, "solid"u8))
                        {
                            isCollisionLayer = true;
                        }

                        if (AuthoringJsonHelper.ContainsAsciiIgnoreCase(ns, "trigger"u8))
                        {
                            isTriggerGroup = true;
                        }
                    }
                }
            }
            else if (headerReader.ValueTextEquals("width"u8))
            {
                if (!headerReader.Read() || !AuthoringJsonHelper.TryReadInt32(ref headerReader, out int w) || w < 0)
                {
                    error = "Invalid Tiled layer 'width'.";
                    return false;
                }

                if (w > 0)
                {
                    layerW = w;
                }
            }
            else if (headerReader.ValueTextEquals("height"u8))
            {
                if (!headerReader.Read() || !AuthoringJsonHelper.TryReadInt32(ref headerReader, out int h) || h < 0)
                {
                    error = "Invalid Tiled layer 'height'.";
                    return false;
                }

                if (h > 0)
                {
                    layerH = h;
                }
            }
            else if (headerReader.ValueTextEquals("visible"u8))
            {
                if (!headerReader.Read() || !AuthoringJsonHelper.TryReadByteFlag(ref headerReader, out byte vis))
                {
                    error = "Invalid Tiled layer 'visible'.";
                    return false;
                }

                visible = vis != 0;
            }
            else if (headerReader.ValueTextEquals("properties"u8))
            {
                if (!headerReader.Read() || headerReader.TokenType != JsonTokenType.StartArray)
                {
                    error = "Tiled layer 'properties' must be an array.";
                    return false;
                }

                while (headerReader.Read() && headerReader.TokenType != JsonTokenType.EndArray)
                {
                    if (headerReader.TokenType != JsonTokenType.StartObject)
                    {
                        error = "Tiled layer property must be an object.";
                        return false;
                    }

                    if (!TryReadTiledProperty(ref headerReader, out bool hasProp, out LevelPropertyData prop, out error))
                    {
                        return false;
                    }

                    if (hasProp && prop.Kind == LevelPropertyKind.Bool && prop.IntValue != 0 && IsCollisionPropertyKey(in prop.KeyText))
                    {
                        isCollisionLayer = true;
                    }
                }
            }
            else if (headerReader.ValueTextEquals("chunks"u8))
            {
                if (!headerReader.Read())
                {
                    error = "Unexpected end of Tiled layer 'chunks'.";
                    return false;
                }

                if (headerReader.TokenType != JsonTokenType.Null)
                {
                    hasChunks = true;
                }

                headerReader.Skip();
            }
            else
            {
                if (!headerReader.Read())
                {
                    error = "Unexpected end of Tiled layer.";
                    return false;
                }

                headerReader.Skip();
            }
        }

        if (kind == TiledLayerKind.TileLayer && hasChunks)
        {
            error = "Tiled chunked tilelayer ('chunks') is not supported; disable 'Infinite' in Tiled Map Properties and export a finite uncompressed 'data' array.";
            return false;
        }

        return true;
    }

    private static bool TryReadTiledProperty(
        ref Utf8JsonReader reader,
        out bool hasProperty,
        out LevelPropertyData prop,
        out string error)
    {
        hasProperty = false;
        prop = default;
        error = string.Empty;

        FixedString64 keyText = default;
        StringId keyHash = StringId.Empty;
        bool typeIsInt = false;
        bool typeIsFloat = false;
        bool typeIsBool = false;
        bool typeIsString = false;

        bool hasBoolVal = false;
        byte boolVal = 0;
        bool hasIntVal = false;
        int intVal = 0;
        bool hasFloatVal = false;
        float floatVal = 0f;
        bool hasStringVal = false;
        FixedString256 strVal = default;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                error = "Unexpected token in Tiled property.";
                return false;
            }

            if (reader.ValueTextEquals("name"u8))
            {
                if (!reader.Read() || !AuthoringJsonHelper.TryReadFixedString64(ref reader, out keyText, out keyHash))
                {
                    error = "Invalid Tiled property 'name'.";
                    return false;
                }
            }
            else if (reader.ValueTextEquals("type"u8))
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of Tiled property 'type'.";
                    return false;
                }

                if (reader.TokenType == JsonTokenType.String && !reader.ValueIsEscaped && !reader.HasValueSequence)
                {
                    ReadOnlySpan<byte> t = reader.ValueSpan;
                    if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "int"u8))
                    {
                        typeIsInt = true;
                    }
                    else if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "float"u8))
                    {
                        typeIsFloat = true;
                    }
                    else if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "bool"u8))
                    {
                        typeIsBool = true;
                    }
                    else if (AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "string"u8) ||
                             AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "file"u8) ||
                             AuthoringJsonHelper.EqualsAsciiIgnoreCase(t, "color"u8))
                    {
                        typeIsString = true;
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("value"u8))
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of Tiled property 'value'.";
                    return false;
                }

                if (reader.TokenType == JsonTokenType.True)
                {
                    boolVal = 1;
                    hasBoolVal = true;
                }
                else if (reader.TokenType == JsonTokenType.False)
                {
                    boolVal = 0;
                    hasBoolVal = true;
                }
                else if (reader.TokenType == JsonTokenType.String)
                {
                    if (!AuthoringJsonHelper.TryReadFixedString256(ref reader, out strVal, out _))
                    {
                        error = "Invalid string 'value' in Tiled property.";
                        return false;
                    }

                    hasStringVal = true;
                }
                else if (reader.TokenType == JsonTokenType.Number)
                {
                    if (reader.TryGetInt32(out int iv))
                    {
                        intVal = iv;
                        hasIntVal = true;
                        floatVal = iv;
                        hasFloatVal = true;
                    }
                    else if (AuthoringJsonHelper.TryReadFloat(ref reader, out float fv))
                    {
                        floatVal = fv;
                        hasFloatVal = true;
                    }
                    else
                    {
                        error = "Non-finite numeric 'value' in Tiled property.";
                        return false;
                    }
                }
                else if (reader.TokenType == JsonTokenType.Null)
                {
                }
                else
                {
                    reader.Skip();
                }
            }
            else
            {
                if (!reader.Read())
                {
                    error = "Unexpected end of Tiled property.";
                    return false;
                }

                reader.Skip();
            }
        }

        if (!keyHash.IsValid)
        {
            return true;
        }

        if (hasBoolVal || (typeIsBool && hasIntVal))
        {
            int b = hasBoolVal ? boolVal : (intVal != 0 ? 1 : 0);
            prop = new LevelPropertyData
            {
                Key = keyHash,
                KeyText = keyText,
                Kind = LevelPropertyKind.Bool,
                IntValue = b,
                FloatValue = b,
            };
            hasProperty = true;
        }
        else if (hasStringVal || (typeIsString && hasStringVal))
        {
            prop = new LevelPropertyData
            {
                Key = keyHash,
                KeyText = keyText,
                Kind = LevelPropertyKind.String,
                StringValue = strVal,
            };
            hasProperty = true;
        }
        else if ((typeIsFloat && hasFloatVal) || (!typeIsInt && hasFloatVal && !hasIntVal))
        {
            prop = new LevelPropertyData
            {
                Key = keyHash,
                KeyText = keyText,
                Kind = LevelPropertyKind.Float,
                FloatValue = floatVal,
            };
            hasProperty = true;
        }
        else if (hasIntVal)
        {
            prop = new LevelPropertyData
            {
                Key = keyHash,
                KeyText = keyText,
                Kind = LevelPropertyKind.Int,
                IntValue = intVal,
                FloatValue = intVal,
            };
            hasProperty = true;
        }

        return true;
    }

    private static bool IsCollisionPropertyKey(in FixedString64 key)
    {
        int len = key.Length > FixedString64.MaxBytes ? FixedString64.MaxBytes : key.Length;
        if (len <= 0)
        {
            return false;
        }

        fixed (byte* p = key.Data)
        {
            return AuthoringJsonHelper.EqualsAsciiIgnoreCase(new ReadOnlySpan<byte>(p, len), "collision"u8);
        }
    }

    private static bool IsTriggerPropertyKey(in FixedString64 key)
    {
        int len = key.Length > FixedString64.MaxBytes ? FixedString64.MaxBytes : key.Length;
        if (len <= 0)
        {
            return false;
        }

        fixed (byte* p = key.Data)
        {
            ReadOnlySpan<byte> s = new ReadOnlySpan<byte>(p, len);
            return AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "isTrigger"u8) ||
                   AuthoringJsonHelper.EqualsAsciiIgnoreCase(s, "trigger"u8);
        }
    }

    private static bool IsLayerMaskPropertyKey(in FixedString64 key)
    {
        int len = key.Length > FixedString64.MaxBytes ? FixedString64.MaxBytes : key.Length;
        if (len <= 0)
        {
            return false;
        }

        fixed (byte* p = key.Data)
        {
            return AuthoringJsonHelper.EqualsAsciiIgnoreCase(new ReadOnlySpan<byte>(p, len), "layerMask"u8);
        }
    }

    private static bool IsTriggerKind(in FixedString64 kind)
    {
        int len = kind.Length > FixedString64.MaxBytes ? FixedString64.MaxBytes : kind.Length;
        if (len <= 0)
        {
            return false;
        }

        fixed (byte* p = kind.Data)
        {
            return AuthoringJsonHelper.EqualsAsciiIgnoreCase(new ReadOnlySpan<byte>(p, len), "trigger"u8);
        }
    }
}

internal static class TilemapImportHelper
{
    public static bool TryResolveTileSize(in TilemapImportOptions options, int tilePixelSize, out Fix32 tileSize, out string error)
    {
        error = string.Empty;
        if (options.TileSizeWorld.Raw > 0)
        {
            tileSize = options.TileSizeWorld;
            return true;
        }

        if (!float.IsFinite(options.PixelsPerUnit) || options.PixelsPerUnit <= 0f)
        {
            tileSize = Fix32.Zero;
            error = $"Invalid TilemapImportOptions.PixelsPerUnit ({options.PixelsPerUnit}); must be finite and > 0.";
            return false;
        }

        float worldSize = tilePixelSize / options.PixelsPerUnit;
        if (!float.IsFinite(worldSize) || worldSize <= 0f)
        {
            tileSize = Fix32.Zero;
            error = "Computed tile world size is non-positive or non-finite.";
            return false;
        }

        tileSize = Fix32.FromFloat(worldSize);
        if (tileSize.Raw <= 0)
        {
            tileSize = Fix32.Zero;
            error = "Computed Fix32 tile world size underflowed to <= 0.";
            return false;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TileCellKind MapIntGridValue(int value, in TilemapImportOptions options, bool fallbackNonZeroSolid)
    {
        if (value <= 0)
        {
            return TileCellKind.Empty;
        }

        if (value == options.OneWayIntValue)
        {
            return TileCellKind.OneWayPlatform;
        }

        if (value == options.SlopeUpRightIntValue)
        {
            return TileCellKind.Slope45UpRight;
        }

        if (value == options.SlopeUpLeftIntValue)
        {
            return TileCellKind.Slope45UpLeft;
        }

        if (value == options.SolidIntValue)
        {
            return TileCellKind.Solid;
        }

        return fallbackNonZeroSolid ? TileCellKind.Solid : TileCellKind.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FloorDiv(int a, int b)
    {
        int q = a / b;
        int r = a % b;
        if (r != 0 && (a < 0) != (b < 0))
        {
            q--;
        }

        return q;
    }
}
