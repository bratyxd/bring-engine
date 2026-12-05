using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using BringEngine.Assets.Data;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Ui;
using Hexa.NET.ImGui;

namespace BringEditor.Core;

public enum EditorLogLevel : byte
{
    Info = 0,
    Warn = 1,
    Error = 2,
}

public readonly struct EditorLogEntry
{
    public readonly DateTime Timestamp;
    public readonly EditorLogLevel Level;
    public readonly string Message;

    public EditorLogEntry(DateTime timestamp, EditorLogLevel level, string message)
    {
        Timestamp = timestamp;
        Level = level;
        Message = message;
    }
}

/// <summary>
/// Bounded ring log displayed in the Bring Editor Console panel.
/// </summary>
public sealed class EditorConsoleLog
{
    public const int MaxEntries = 512;

    private readonly List<EditorLogEntry> _entries = new(128);
    private bool _autoScroll = true;
    private bool _scrollToBottom;

    public IReadOnlyList<EditorLogEntry> Entries => _entries;

    public void Info(string message) => Add(EditorLogLevel.Info, message);

    public void Warn(string message) => Add(EditorLogLevel.Warn, message);

    public void Error(string message) => Add(EditorLogLevel.Error, message);

    public void Add(EditorLogLevel level, string message)
    {
        if (_entries.Count >= MaxEntries)
        {
            _entries.RemoveAt(0);
        }

        _entries.Add(new EditorLogEntry(DateTime.Now, level, message));
        if (_autoScroll)
        {
            _scrollToBottom = true;
        }
    }

    public void Clear()
    {
        _entries.Clear();
    }

    public void DrawPanel()
    {
        if (!ImGui.Begin("Console"))
        {
            ImGui.End();
            return;
        }

        if (ImGui.SmallButton("Clear"))
        {
            Clear();
        }

        ImGui.SameLine();
        ImGui.Checkbox("Auto-scroll", ref _autoScroll);
        ImGui.SameLine();
        ImGuiFieldHelpers.TextDisabledUnformatted($"({_entries.Count} entries)");
        ImGui.Separator();

        if (ImGui.BeginChild("ConsoleScrollRegion", Vector2.Zero, ImGuiChildFlags.None, ImGuiWindowFlags.HorizontalScrollbar))
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                EditorLogEntry e = _entries[i];
                Vector4 col = e.Level switch
                {
                    EditorLogLevel.Error => new Vector4(1.00f, 0.38f, 0.36f, 1f),
                    EditorLogLevel.Warn => new Vector4(1.00f, 0.80f, 0.32f, 1f),
                    _ => new Vector4(0.84f, 0.88f, 0.94f, 1f),
                };

                string tag = e.Level switch
                {
                    EditorLogLevel.Error => "ERR",
                    EditorLogLevel.Warn => "WRN",
                    _ => "INF",
                };

                ImGui.PushStyleColor(ImGuiCol.Text, col);
                ImGui.TextUnformatted($"[{e.Timestamp:HH:mm:ss}] [{tag}] {e.Message}");
                ImGui.PopStyleColor();
            }

            if (_scrollToBottom)
            {
                ImGui.SetScrollHereY(1.0f);
                _scrollToBottom = false;
            }
        }

        ImGui.EndChild();
        ImGui.End();
    }
}

/// <summary>
/// Compact UTF-8 JSON snapshot Undo/Redo stack (capped at <see cref="MaxSnapshots"/> entries).
/// </summary>
public sealed class EditorUndoStack
{
    public const int MaxSnapshots = 64;

    private readonly List<byte[]> _snapshots = new(MaxSnapshots);
    private int _cursor = -1;

    public int Count => _snapshots.Count;

    public int Cursor => _cursor;

    public bool CanUndo => _cursor > 0;

    public bool CanRedo => _cursor >= 0 && _cursor + 1 < _snapshots.Count;

    public void Reset(byte[] initialSnapshot)
    {
        _snapshots.Clear();
        _snapshots.Add(initialSnapshot);
        _cursor = 0;
    }

    public bool Push(byte[] snapshot)
    {
        if (_cursor >= 0 && _cursor < _snapshots.Count && _snapshots[_cursor].AsSpan().SequenceEqual(snapshot))
        {
            return false;
        }

        if (_cursor + 1 < _snapshots.Count)
        {
            _snapshots.RemoveRange(_cursor + 1, _snapshots.Count - (_cursor + 1));
        }

        _snapshots.Add(snapshot);
        if (_snapshots.Count > MaxSnapshots)
        {
            _snapshots.RemoveAt(0);
        }

        _cursor = _snapshots.Count - 1;
        return true;
    }

    public bool TryUndo(out byte[] snapshot)
    {
        if (!CanUndo)
        {
            snapshot = Array.Empty<byte>();
            return false;
        }

        _cursor--;
        snapshot = _snapshots[_cursor];
        return true;
    }

    public bool TryRedo(out byte[] snapshot)
    {
        if (!CanRedo)
        {
            snapshot = Array.Empty<byte>();
            return false;
        }

        _cursor++;
        snapshot = _snapshots[_cursor];
        return true;
    }
}

/// <summary>
/// Authoring document wrapping <see cref="VfxPresetData"/> with JSON round-trip, dirty tracking, and Undo/Redo.
/// </summary>
public sealed class VfxDocument
{
    public VfxPresetData Preset;
    public string? FilePath;
    public bool IsDirty;
    public readonly EditorUndoStack Undo = new();

    public VfxDocument()
    {
        NewDefault();
    }

    public string DisplayName => string.IsNullOrEmpty(FilePath)
        ? $"{(Preset.Name.Length > 0 ? Preset.Name.ToString() : "untitled")}.vfx.json"
        : Path.GetFileName(FilePath);

    public void NewDefault()
    {
        Preset = VfxPresetData.Default;
        FilePath = null;
        IsDirty = false;
        Undo.Reset(VfxDataSystem.SerializeToUtf8(in Preset, indented: false));
    }

    public void CommitUndo()
    {
        byte[] snap = VfxDataSystem.SerializeToUtf8(in Preset, indented: false);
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

        if (!VfxDataSystem.TryLoadFromBytes(snap, out VfxPresetData loaded, out _))
        {
            return false;
        }

        Preset = loaded;
        IsDirty = true;
        return true;
    }

    public bool TryRedo()
    {
        if (!Undo.TryRedo(out byte[] snap))
        {
            return false;
        }

        if (!VfxDataSystem.TryLoadFromBytes(snap, out VfxPresetData loaded, out _))
        {
            return false;
        }

        Preset = loaded;
        IsDirty = true;
        return true;
    }

    public bool TryLoadFromFile(string path, out string error)
    {
        if (!VfxDataSystem.TryLoadFromFile(path, out VfxPresetData loaded, out error))
        {
            return false;
        }

        Preset = loaded;
        FilePath = Path.GetFullPath(path);
        IsDirty = false;
        Undo.Reset(VfxDataSystem.SerializeToUtf8(in Preset, indented: false));
        return true;
    }

    public bool Save(out string error)
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            error = "No file path set for VFX document. Use Save As.";
            return false;
        }

        return SaveAs(FilePath, out error);
    }

    public bool SaveAs(string path, out string error)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            VfxDataSystem.SaveToFile(fullPath, in Preset, indented: true);
            FilePath = fullPath;
            IsDirty = false;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}

/// <summary>
/// Authoring document wrapping <see cref="LookPresetData"/> with JSON round-trip, dirty tracking, and Undo/Redo.
/// </summary>
public sealed class LookDocument
{
    public LookPresetData Preset;
    public string? FilePath;
    public bool IsDirty;
    public readonly EditorUndoStack Undo = new();

    public LookDocument()
    {
        NewDefault();
    }

    public string DisplayName => string.IsNullOrEmpty(FilePath)
        ? $"{(Preset.Name.Length > 0 ? Preset.Name.ToString() : "untitled")}.look.json"
        : Path.GetFileName(FilePath);

    public void NewDefault()
    {
        Preset = LookPresetData.Default;
        FilePath = null;
        IsDirty = false;
        Undo.Reset(LookDataSystem.SerializeToUtf8(in Preset, indented: false));
    }

    public void CommitUndo()
    {
        byte[] snap = LookDataSystem.SerializeToUtf8(in Preset, indented: false);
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

        if (!LookDataSystem.TryLoadFromBytes(snap, out LookPresetData loaded, out _))
        {
            return false;
        }

        Preset = loaded;
        IsDirty = true;
        return true;
    }

    public bool TryRedo()
    {
        if (!Undo.TryRedo(out byte[] snap))
        {
            return false;
        }

        if (!LookDataSystem.TryLoadFromBytes(snap, out LookPresetData loaded, out _))
        {
            return false;
        }

        Preset = loaded;
        IsDirty = true;
        return true;
    }

    public bool TryLoadFromFile(string path, out string error)
    {
        if (!LookDataSystem.TryLoadFromFile(path, out LookPresetData loaded, out error))
        {
            return false;
        }

        Preset = loaded;
        FilePath = Path.GetFullPath(path);
        IsDirty = false;
        Undo.Reset(LookDataSystem.SerializeToUtf8(in Preset, indented: false));
        return true;
    }

    public bool Save(out string error)
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            error = "No file path set for Look preset document. Use Save As.";
            return false;
        }

        return SaveAs(FilePath, out error);
    }

    public bool SaveAs(string path, out string error)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            LookDataSystem.SaveToFile(fullPath, in Preset, indented: true);
            FilePath = fullPath;
            IsDirty = false;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}

/// <summary>
/// Authoring document wrapping <see cref="LevelAssetData"/> tables with guaranteed leak-free arena marshaling,
/// marker property maintenance, JSON round-trip, and Undo/Redo.
/// </summary>
public sealed unsafe class LevelDocument
{
    public string Name = "starter_level";
    public string LookPresetPath = string.Empty;
    public string TilemapPath = string.Empty;
    public readonly List<LevelObjectData> Objects = new();
    public readonly List<LevelColliderData> Colliders = new();
    public readonly List<LevelMarkerData> Markers = new();
    public readonly List<LevelPropertyData> Properties = new();
    public string? FilePath;
    public bool IsDirty;
    public readonly EditorUndoStack Undo = new();

    public LevelDocument()
    {
        NewDefault();
    }

    public string DisplayName => string.IsNullOrEmpty(FilePath)
        ? $"{(string.IsNullOrWhiteSpace(Name) ? "untitled" : Name)}.blevel.json"
        : Path.GetFileName(FilePath);

    public void NewDefault()
    {
        Name = "starter_level";
        LookPresetPath = string.Empty;
        TilemapPath = string.Empty;
        Objects.Clear();
        Colliders.Clear();
        Markers.Clear();
        Properties.Clear();

        LevelObjectData floor = LevelObjectData.Default;
        floor.Id = StringId.Hash("ground_platform");
        floor.Name = FixedString64.From("GroundPlatform");
        floor.Kind = LevelObjectKind.GltfModel;
        floor.AssetName = FixedString256.From("__preview_box__");
        floor.Position = new Vec3(0f, -0.25f, 0f);
        floor.Scale = new Vec3(14f, 0.5f, 14f);
        floor.Color = new ColorF(0.24f, 0.28f, 0.35f, 1f);
        Objects.Add(floor);

        LevelObjectData pillar = LevelObjectData.Default;
        pillar.Id = StringId.Hash("center_crystal");
        pillar.Name = FixedString64.From("HeroCrystal");
        pillar.Kind = LevelObjectKind.GltfModel;
        pillar.AssetName = FixedString256.From("__preview_crystal__");
        pillar.Position = new Vec3(0f, 0.2f, 0f);
        pillar.Scale = new Vec3(1.1f, 1.1f, 1.1f);
        pillar.Color = new ColorF(0.25f, 0.85f, 1.0f, 1f);
        Objects.Add(pillar);

        LevelObjectData crate = LevelObjectData.Default;
        crate.Id = StringId.Hash("crate_01");
        crate.Name = FixedString64.From("Crate01");
        crate.Kind = LevelObjectKind.GltfModel;
        crate.AssetName = FixedString256.From("__preview_box__");
        crate.Position = new Vec3(3.0f, 0.5f, -1.5f);
        crate.RotationEulerDeg = new Vec3(0f, 25f, 0f);
        crate.Scale = new Vec3(1.2f, 1.0f, 1.2f);
        crate.Color = new ColorF(0.82f, 0.54f, 0.28f, 1f);
        Objects.Add(crate);

        LevelObjectData light = LevelObjectData.Default;
        light.Id = StringId.Hash("key_point_light");
        light.Name = FixedString64.From("WarmPointLight");
        light.Kind = LevelObjectKind.PointLight;
        light.Position = new Vec3(-2.5f, 2.8f, 2.2f);
        light.Color = new ColorF(1.0f, 0.82f, 0.55f, 1f);
        light.LightRadius = 10f;
        light.LightIntensity = 2.4f;
        Objects.Add(light);

        LevelObjectData emitter = LevelObjectData.Default;
        emitter.Id = StringId.Hash("spark_emitter");
        emitter.Name = FixedString64.From("SparkEmitter");
        emitter.Kind = LevelObjectKind.ParticleEmitter;
        emitter.Position = new Vec3(0f, 2.2f, 0f);
        emitter.Color = ColorF.Gold;
        Objects.Add(emitter);

        Colliders.Add(new LevelColliderData
        {
            Id = StringId.Hash("floor_collider"),
            Name = FixedString64.From("FloorCollider"),
            Kind = LevelColliderKind.Box3D,
            Center = new Vec3(0f, -0.25f, 0f),
            HalfExtents = new Vec3(7f, 0.25f, 7f),
            Radius = 0.5f,
            LayerMask = 1u,
            IsTrigger = 0,
        });

        Properties.Add(new LevelPropertyData
        {
            Key = StringId.Hash("team"),
            KeyText = FixedString64.From("team"),
            Kind = LevelPropertyKind.Int,
            IntValue = 1,
            FloatValue = 1f,
        });

        Markers.Add(new LevelMarkerData
        {
            Id = StringId.Hash("player_spawn_0"),
            Name = FixedString64.From("PlayerSpawn0"),
            Kind = StringId.Hash("PlayerSpawn"),
            KindText = FixedString64.From("PlayerSpawn"),
            Position = new Vec3(-3.0f, 0.0f, 3.0f),
            RotationEulerDeg = Vec3.Zero,
            Scale = Vec3.One,
            PropertyStart = 0,
            PropertyCount = 1,
        });

        FilePath = null;
        IsDirty = false;
        Undo.Reset(SerializeToUtf8(indented: false));
    }

    public void NewEmpty(string? name = null)
    {
        Name = string.IsNullOrWhiteSpace(name) ? "empty_scene" : name;
        LookPresetPath = string.Empty;
        TilemapPath = string.Empty;
        Objects.Clear();
        Colliders.Clear();
        Markers.Clear();
        Properties.Clear();
        FilePath = null;
        IsDirty = false;
        Undo.Reset(SerializeToUtf8(indented: false));
    }

    public LevelAssetData MaterializeIntoArena(ref LinearArena dstArena)
    {
        LevelObjectData* objs = Objects.Count > 0 ? dstArena.Alloc<LevelObjectData>(Objects.Count, 64) : null;
        for (int i = 0; i < Objects.Count; i++)
        {
            objs[i] = Objects[i];
        }

        LevelColliderData* cols = Colliders.Count > 0 ? dstArena.Alloc<LevelColliderData>(Colliders.Count, 64) : null;
        for (int i = 0; i < Colliders.Count; i++)
        {
            cols[i] = Colliders[i];
        }

        LevelMarkerData* mks = Markers.Count > 0 ? dstArena.Alloc<LevelMarkerData>(Markers.Count, 64) : null;
        for (int i = 0; i < Markers.Count; i++)
        {
            mks[i] = Markers[i];
        }

        LevelPropertyData* props = Properties.Count > 0 ? dstArena.Alloc<LevelPropertyData>(Properties.Count, 64) : null;
        for (int i = 0; i < Properties.Count; i++)
        {
            props[i] = Properties[i];
        }

        return new LevelAssetData
        {
            SchemaVersion = LevelDataSystem.CurrentSchemaVersion,
            Name = FixedString64.From(Name),
            LookPresetPath = FixedString256.From(LookPresetPath),
            TilemapPath = FixedString256.From(TilemapPath),
            Objects = objs,
            ObjectCount = Objects.Count,
            Colliders = cols,
            ColliderCount = Colliders.Count,
            Markers = mks,
            MarkerCount = Markers.Count,
            Properties = props,
            PropertyCount = Properties.Count,
        };
    }

    public byte[] SerializeToUtf8(bool indented = true)
    {
        nuint bytesNeeded = EstimateArenaBytes();
        LinearArena arena = LinearArena.Create(bytesNeeded, StringId.Hash("LevelDocSerialize").Value);
        try
        {
            LevelAssetData asset = MaterializeIntoArena(ref arena);
            return LevelDataSystem.SerializeToUtf8(in asset, indented);
        }
        finally
        {
            arena.Dispose();
        }
    }

    public bool TryLoadFromBytes(ReadOnlySpan<byte> utf8, out string error)
    {
        nuint arenaCap = (nuint)Math.Max(256 * 1024, utf8.Length * 8 + 65536);
        LinearArena arena = LinearArena.Create(arenaCap, StringId.Hash("LevelDocLoad").Value);
        try
        {
            if (!LevelDataSystem.TryLoadFromBytes(utf8, ref arena, out LevelAssetData loaded, out error))
            {
                return false;
            }

            CopyFromAsset(in loaded);
            return true;
        }
        finally
        {
            arena.Dispose();
        }
    }

    public bool TryLoadFromFile(string path, out string error)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"Level file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (!TryLoadFromBytes(bytes, out error))
            {
                return false;
            }

            FilePath = Path.GetFullPath(path);
            IsDirty = false;
            Undo.Reset(SerializeToUtf8(indented: false));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool Save(out string error)
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            error = "No file path set for Level document. Use Save As.";
            return false;
        }

        return SaveAs(FilePath, out error);
    }

    public bool SaveAs(string path, out string error)
    {
        LinearArena arena = LinearArena.Create(EstimateArenaBytes(), StringId.Hash("LevelDocSave").Value);
        try
        {
            string fullPath = Path.GetFullPath(path);
            LevelAssetData asset = MaterializeIntoArena(ref arena);
            LevelDataSystem.SaveToFile(fullPath, in asset, indented: true);
            FilePath = fullPath;
            IsDirty = false;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            arena.Dispose();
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

        if (!TryLoadFromBytes(snap, out _))
        {
            return false;
        }

        IsDirty = true;
        return true;
    }

    public bool TryRedo()
    {
        if (!Undo.TryRedo(out byte[] snap))
        {
            return false;
        }

        if (!TryLoadFromBytes(snap, out _))
        {
            return false;
        }

        IsDirty = true;
        return true;
    }

    public bool WouldCreateParentCycle(int childIndex, int newParentIndex)
    {
        if (newParentIndex < 0)
        {
            return false;
        }

        if (childIndex == newParentIndex)
        {
            return true;
        }

        int cur = newParentIndex;
        int guard = Objects.Count + 1;
        while (cur >= 0 && cur < Objects.Count && guard-- > 0)
        {
            if (cur == childIndex)
            {
                return true;
            }

            cur = Objects[cur].ParentIndex;
        }

        return false;
    }

    public void RemoveObjectAt(int index)
    {
        if ((uint)index >= (uint)Objects.Count)
        {
            return;
        }

        int removedParent = Objects[index].ParentIndex;
        Objects.RemoveAt(index);
        for (int i = 0; i < Objects.Count; i++)
        {
            LevelObjectData obj = Objects[i];
            if (obj.ParentIndex == index)
            {
                obj.ParentIndex = removedParent > index ? removedParent - 1 : removedParent;
            }
            else if (obj.ParentIndex > index)
            {
                obj.ParentIndex--;
            }

            Objects[i] = obj;
        }
    }

    public void AddMarkerProperty(int markerIndex, LevelPropertyData property)
    {
        if ((uint)markerIndex >= (uint)Markers.Count)
        {
            return;
        }

        LevelMarkerData mk = Markers[markerIndex];
        int insertPos = mk.PropertyCount > 0
            ? Math.Clamp(mk.PropertyStart + mk.PropertyCount, 0, Properties.Count)
            : Properties.Count;
        if (mk.PropertyCount <= 0)
        {
            mk.PropertyStart = insertPos;
        }

        Properties.Insert(insertPos, property);
        mk.PropertyCount++;
        Markers[markerIndex] = mk;

        for (int i = 0; i < Markers.Count; i++)
        {
            if (i == markerIndex)
            {
                continue;
            }

            LevelMarkerData other = Markers[i];
            if (other.PropertyCount > 0 && other.PropertyStart >= insertPos)
            {
                other.PropertyStart++;
                Markers[i] = other;
            }
        }
    }

    public void RemoveMarkerProperty(int markerIndex, int localPropIndex)
    {
        if ((uint)markerIndex >= (uint)Markers.Count)
        {
            return;
        }

        LevelMarkerData mk = Markers[markerIndex];
        if ((uint)localPropIndex >= (uint)mk.PropertyCount)
        {
            return;
        }

        int absIdx = mk.PropertyStart + localPropIndex;
        if ((uint)absIdx >= (uint)Properties.Count)
        {
            return;
        }

        Properties.RemoveAt(absIdx);
        mk.PropertyCount--;
        if (mk.PropertyCount <= 0)
        {
            mk.PropertyStart = 0;
            mk.PropertyCount = 0;
        }

        Markers[markerIndex] = mk;

        for (int i = 0; i < Markers.Count; i++)
        {
            if (i == markerIndex)
            {
                continue;
            }

            LevelMarkerData other = Markers[i];
            if (other.PropertyCount > 0 && other.PropertyStart > absIdx)
            {
                other.PropertyStart--;
                Markers[i] = other;
            }
        }
    }

    public void RemoveMarkerAt(int markerIndex)
    {
        if ((uint)markerIndex >= (uint)Markers.Count)
        {
            return;
        }

        LevelMarkerData mk = Markers[markerIndex];
        int propStart = mk.PropertyStart;
        int propCount = mk.PropertyCount;
        Markers.RemoveAt(markerIndex);

        if (propCount > 0 && propStart >= 0 && propStart + propCount <= Properties.Count)
        {
            Properties.RemoveRange(propStart, propCount);
            for (int i = 0; i < Markers.Count; i++)
            {
                LevelMarkerData other = Markers[i];
                if (other.PropertyCount > 0 && other.PropertyStart > propStart)
                {
                    other.PropertyStart -= propCount;
                    Markers[i] = other;
                }
            }
        }
    }

    private void CopyFromAsset(in LevelAssetData loaded)
    {
        Name = loaded.Name.Length > 0 ? loaded.Name.ToString() : "level";
        LookPresetPath = loaded.LookPresetPath.Length > 0 ? loaded.LookPresetPath.ToString() : string.Empty;
        TilemapPath = loaded.TilemapPath.Length > 0 ? loaded.TilemapPath.ToString() : string.Empty;

        Objects.Clear();
        if (loaded.Objects != null && loaded.ObjectCount > 0)
        {
            for (int i = 0; i < loaded.ObjectCount; i++)
            {
                Objects.Add(loaded.Objects[i]);
            }
        }

        Colliders.Clear();
        if (loaded.Colliders != null && loaded.ColliderCount > 0)
        {
            for (int i = 0; i < loaded.ColliderCount; i++)
            {
                Colliders.Add(loaded.Colliders[i]);
            }
        }

        Markers.Clear();
        if (loaded.Markers != null && loaded.MarkerCount > 0)
        {
            for (int i = 0; i < loaded.MarkerCount; i++)
            {
                Markers.Add(loaded.Markers[i]);
            }
        }

        Properties.Clear();
        if (loaded.Properties != null && loaded.PropertyCount > 0)
        {
            for (int i = 0; i < loaded.PropertyCount; i++)
            {
                Properties.Add(loaded.Properties[i]);
            }
        }
    }

    private nuint EstimateArenaBytes()
    {
        ulong total = 16384UL;
        total += (ulong)Objects.Count * (ulong)sizeof(LevelObjectData) + 256UL;
        total += (ulong)Colliders.Count * (ulong)sizeof(LevelColliderData) + 256UL;
        total += (ulong)Markers.Count * (ulong)sizeof(LevelMarkerData) + 256UL;
        total += (ulong)Properties.Count * (ulong)sizeof(LevelPropertyData) + 256UL;
        return (nuint)Math.Max(65536UL, total * 2UL);
    }
}

/// <summary>
/// Authoring document wrapping <see cref="UiLayoutAsset"/> nodes with guaranteed leak-free arena marshaling,
/// tree editing helpers, JSON round-trip, and Undo/Redo.
/// </summary>
public sealed unsafe class UiDocument
{
    public string Name = "hud_main";
    public float ReferenceWidth = 1280f;
    public float ReferenceHeight = 720f;
    public readonly List<UiLayoutNodeData> Nodes = new();
    public string? FilePath;
    public bool IsDirty;
    public readonly EditorUndoStack Undo = new();

    public UiDocument()
    {
        NewDefault();
    }

    public string DisplayName => string.IsNullOrEmpty(FilePath)
        ? $"{(string.IsNullOrWhiteSpace(Name) ? "untitled" : Name)}.ui.json"
        : Path.GetFileName(FilePath);

    public void NewDefault()
    {
        Name = "hud_main";
        ReferenceWidth = 1280f;
        ReferenceHeight = 720f;
        Nodes.Clear();

        // 0: Centered card panel
        UiStyle cardStyle = UiStyle.DefaultPanel(new ColorF(0.08f, 0.11f, 0.17f, 0.94f));
        cardStyle.Direction = UiLayoutDirection.Column;
        cardStyle.Anchor = UiAnchor.Center;
        cardStyle.Width = UiSize.Fixed(440f);
        cardStyle.Height = UiSize.Fit(320f);
        cardStyle.Padding = UiEdges.All(20f);
        cardStyle.Gap = 12f;
        cardStyle.AlignItems = UiAlign.Stretch;

        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("root_panel"),
            IdText = FixedString64.From("root_panel"),
            Name = FixedString64.From("MainMenuCard"),
            ParentIndex = -1,
            Kind = UiNodeKind.Container,
            Style = cardStyle,
            Visible = 1,
        });

        // 1: Header title label
        UiStyle titleStyle = UiStyle.DefaultLabel(default, 0.62f, new ColorF(0.32f, 0.86f, 1.0f, 1f));
        titleStyle.TextAlignH = TextAlignmentH.Center;
        titleStyle.Width = UiSize.Grow(1f);
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("title_label"),
            IdText = FixedString64.From("title_label"),
            Name = FixedString64.From("TitleLabel"),
            ParentIndex = 0,
            Kind = UiNodeKind.Label,
            Style = titleStyle,
            Text = FixedString256.From("BRING ENGINE HUD"),
            Visible = 1,
        });

        // 2: Health progress bar
        UiStyle hpStyle = UiStyle.DefaultProgressBar(380f, 22f);
        hpStyle.Width = UiSize.Grow(1f);
        hpStyle.AccentColor = new ColorF(0.24f, 0.85f, 0.48f, 1f);
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("hp_bar"),
            IdText = FixedString64.From("hp_bar"),
            Name = FixedString64.From("HealthBar"),
            ParentIndex = 0,
            Kind = UiNodeKind.ProgressBar,
            Style = hpStyle,
            MinValue = 0f,
            MaxValue = 100f,
            DefaultFloat = 76f,
            Visible = 1,
        });

        // 3: Volume slider
        UiStyle sliderStyle = UiStyle.DefaultProgressBar(380f, 24f);
        sliderStyle.Width = UiSize.Grow(1f);
        sliderStyle.AccentColor = new ColorF(0.28f, 0.72f, 0.98f, 1f);
        sliderStyle.BlockPointer = 1;
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("volume_slider"),
            IdText = FixedString64.From("volume_slider"),
            Name = FixedString64.From("MasterVolume"),
            ParentIndex = 0,
            Kind = UiNodeKind.Slider,
            Style = sliderStyle,
            MinValue = 0f,
            MaxValue = 1f,
            DefaultFloat = 0.7f,
            Visible = 1,
        });

        // 4: Toggle checkbox
        UiStyle toggleStyle = UiStyle.DefaultButton(default);
        toggleStyle.Width = UiSize.Grow(1f);
        toggleStyle.Height = UiSize.Fixed(36f);
        toggleStyle.TextAlignH = TextAlignmentH.Left;
        toggleStyle.BackgroundColor = new ColorF(0.12f, 0.16f, 0.24f, 0.95f);
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("vsync_toggle"),
            IdText = FixedString64.From("vsync_toggle"),
            Name = FixedString64.From("VsyncToggle"),
            ParentIndex = 0,
            Kind = UiNodeKind.Toggle,
            Style = toggleStyle,
            Text = FixedString256.From("Enable Bloom & Post-FX"),
            DefaultBool = 1,
            Visible = 1,
        });

        // 5: Text input
        UiStyle inputStyle = UiStyle.DefaultButton(default);
        inputStyle.Width = UiSize.Grow(1f);
        inputStyle.Height = UiSize.Fixed(36f);
        inputStyle.TextAlignH = TextAlignmentH.Left;
        inputStyle.BackgroundColor = new ColorF(0.06f, 0.08f, 0.13f, 0.98f);
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("player_name"),
            IdText = FixedString64.From("player_name"),
            Name = FixedString64.From("PlayerNameInput"),
            ParentIndex = 0,
            Kind = UiNodeKind.TextInput,
            Style = inputStyle,
            Text = FixedString256.From("Pilot_01"),
            Visible = 1,
        });

        // 6: Action button row
        UiStyle rowStyle = UiStyle.DefaultContainer();
        rowStyle.Direction = UiLayoutDirection.Row;
        rowStyle.Width = UiSize.Grow(1f);
        rowStyle.Height = UiSize.Fit(42f);
        rowStyle.Padding = default;
        rowStyle.Gap = 10f;
        rowStyle.JustifyContent = UiJustify.SpaceBetween;
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("button_row"),
            IdText = FixedString64.From("button_row"),
            Name = FixedString64.From("ButtonRow"),
            ParentIndex = 0,
            Kind = UiNodeKind.Container,
            Style = rowStyle,
            Visible = 1,
        });

        // 7: Play button
        UiStyle playBtn = UiStyle.DefaultButton(default);
        playBtn.Width = UiSize.Grow(1f);
        playBtn.Height = UiSize.Fixed(42f);
        playBtn.BackgroundColor = new ColorF(0.16f, 0.48f, 0.72f, 1f);
        playBtn.HoverColor = new ColorF(0.22f, 0.62f, 0.88f, 1f);
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("play_btn"),
            IdText = FixedString64.From("play_btn"),
            Name = FixedString64.From("PlayButton"),
            ParentIndex = 6,
            Kind = UiNodeKind.Button,
            Style = playBtn,
            Text = FixedString256.From("Launch Mission"),
            Visible = 1,
        });

        // 8: Quit button
        UiStyle quitBtn = UiStyle.DefaultButton(default);
        quitBtn.Width = UiSize.Fixed(120f);
        quitBtn.Height = UiSize.Fixed(42f);
        quitBtn.BackgroundColor = new ColorF(0.24f, 0.16f, 0.20f, 1f);
        quitBtn.HoverColor = new ColorF(0.36f, 0.20f, 0.25f, 1f);
        Nodes.Add(new UiLayoutNodeData
        {
            Id = StringId.Hash("quit_btn"),
            IdText = FixedString64.From("quit_btn"),
            Name = FixedString64.From("QuitButton"),
            ParentIndex = 6,
            Kind = UiNodeKind.Button,
            Style = quitBtn,
            Text = FixedString256.From("Back"),
            Visible = 1,
        });

        FilePath = null;
        IsDirty = false;
        Undo.Reset(SerializeToUtf8(indented: false));
    }

    public UiLayoutAsset MaterializeIntoArena(ref LinearArena dstArena)
    {
        UiLayoutNodeData* nodes = Nodes.Count > 0 ? dstArena.Alloc<UiLayoutNodeData>(Nodes.Count, 64) : null;
        for (int i = 0; i < Nodes.Count; i++)
        {
            UiLayoutNodeData n = Nodes[i];
            if (n.IdText.Length > 0)
            {
                n.Id = n.IdText.ToStringId();
            }

            nodes[i] = n;
        }

        return new UiLayoutAsset
        {
            SchemaVersion = UiLayoutAsset.CurrentSchemaVersion,
            Name = FixedString64.From(Name),
            ReferenceWidth = ReferenceWidth > 1f ? ReferenceWidth : 1280f,
            ReferenceHeight = ReferenceHeight > 1f ? ReferenceHeight : 720f,
            Nodes = nodes,
            NodeCount = Nodes.Count,
        };
    }

    public byte[] SerializeToUtf8(bool indented = true)
    {
        LinearArena arena = LinearArena.Create(EstimateArenaBytes(), StringId.Hash("UiDocSerialize").Value);
        try
        {
            UiLayoutAsset asset = MaterializeIntoArena(ref arena);
            return UiLayoutSystem.SerializeToUtf8(in asset, indented);
        }
        finally
        {
            arena.Dispose();
        }
    }

    public bool TryLoadFromBytes(ReadOnlySpan<byte> utf8, out string error)
    {
        nuint arenaCap = (nuint)Math.Max(256 * 1024, utf8.Length * 12 + 65536);
        LinearArena arena = LinearArena.Create(arenaCap, StringId.Hash("UiDocLoad").Value);
        try
        {
            if (!UiLayoutSystem.TryLoadFromBytes(utf8, ref arena, out UiLayoutAsset loaded, out error))
            {
                return false;
            }

            Name = loaded.Name.Length > 0 ? loaded.Name.ToString() : "ui_layout";
            ReferenceWidth = loaded.ReferenceWidth > 1f ? loaded.ReferenceWidth : 1280f;
            ReferenceHeight = loaded.ReferenceHeight > 1f ? loaded.ReferenceHeight : 720f;
            Nodes.Clear();
            if (loaded.Nodes != null && loaded.NodeCount > 0)
            {
                for (int i = 0; i < loaded.NodeCount; i++)
                {
                    Nodes.Add(loaded.Nodes[i]);
                }
            }

            return true;
        }
        finally
        {
            arena.Dispose();
        }
    }

    public bool TryLoadFromFile(string path, out string error)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"UI layout file not found: '{path}'.";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (!TryLoadFromBytes(bytes, out error))
            {
                return false;
            }

            FilePath = Path.GetFullPath(path);
            IsDirty = false;
            Undo.Reset(SerializeToUtf8(indented: false));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool Save(out string error)
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            error = "No file path set for UI layout document. Use Save As.";
            return false;
        }

        return SaveAs(FilePath, out error);
    }

    public bool SaveAs(string path, out string error)
    {
        LinearArena arena = LinearArena.Create(EstimateArenaBytes(), StringId.Hash("UiDocSave").Value);
        try
        {
            string fullPath = Path.GetFullPath(path);
            UiLayoutAsset asset = MaterializeIntoArena(ref arena);
            UiLayoutSystem.SaveToFile(fullPath, in asset, indented: true);
            FilePath = fullPath;
            IsDirty = false;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            arena.Dispose();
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

        if (!TryLoadFromBytes(snap, out _))
        {
            return false;
        }

        IsDirty = true;
        return true;
    }

    public bool TryRedo()
    {
        if (!Undo.TryRedo(out byte[] snap))
        {
            return false;
        }

        if (!TryLoadFromBytes(snap, out _))
        {
            return false;
        }

        IsDirty = true;
        return true;
    }

    public bool WouldCreateCycle(int nodeIndex, int newParentIndex)
    {
        if (newParentIndex < 0)
        {
            return false;
        }

        if (nodeIndex == newParentIndex)
        {
            return true;
        }

        int cur = newParentIndex;
        int guard = Nodes.Count + 1;
        while (cur >= 0 && cur < Nodes.Count && guard-- > 0)
        {
            if (cur == nodeIndex)
            {
                return true;
            }

            cur = Nodes[cur].ParentIndex;
        }

        return false;
    }

    public void RemoveNodeSubtree(int index)
    {
        if ((uint)index >= (uint)Nodes.Count)
        {
            return;
        }

        bool[] removeMask = new bool[Nodes.Count];
        removeMask[index] = true;
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = 0; i < Nodes.Count; i++)
            {
                if (!removeMask[i])
                {
                    int p = Nodes[i].ParentIndex;
                    if (p >= 0 && p < Nodes.Count && removeMask[p])
                    {
                        removeMask[i] = true;
                        changed = true;
                    }
                }
            }
        }

        int[] remap = new int[Nodes.Count];
        int nextIdx = 0;
        for (int i = 0; i < Nodes.Count; i++)
        {
            remap[i] = removeMask[i] ? -1 : nextIdx++;
        }

        var kept = new List<UiLayoutNodeData>(nextIdx);
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (removeMask[i])
            {
                continue;
            }

            UiLayoutNodeData n = Nodes[i];
            if (n.ParentIndex >= 0 && n.ParentIndex < remap.Length)
            {
                n.ParentIndex = remap[n.ParentIndex];
            }

            kept.Add(n);
        }

        Nodes.Clear();
        Nodes.AddRange(kept);
    }

    public int MoveNodeSibling(int index, int delta)
    {
        if ((uint)index >= (uint)Nodes.Count || delta == 0)
        {
            return index;
        }

        int parent = Nodes[index].ParentIndex;
        var siblings = new List<int>();
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].ParentIndex == parent)
            {
                siblings.Add(i);
            }
        }

        int pos = siblings.IndexOf(index);
        int targetPos = pos + delta;
        if (pos < 0 || targetPos < 0 || targetPos >= siblings.Count)
        {
            return index;
        }

        int idxA = siblings[pos];
        int idxB = siblings[targetPos];

        // Swap indices idxA and idxB in Nodes and fix all ParentIndex pointers referencing them
        UiLayoutNodeData tmp = Nodes[idxA];
        Nodes[idxA] = Nodes[idxB];
        Nodes[idxB] = tmp;

        for (int i = 0; i < Nodes.Count; i++)
        {
            UiLayoutNodeData n = Nodes[i];
            if (n.ParentIndex == idxA)
            {
                n.ParentIndex = idxB;
                Nodes[i] = n;
            }
            else if (n.ParentIndex == idxB)
            {
                n.ParentIndex = idxA;
                Nodes[i] = n;
            }
        }

        return idxB;
    }

    private nuint EstimateArenaBytes()
    {
        ulong total = 16384UL + (ulong)Nodes.Count * (ulong)sizeof(UiLayoutNodeData) * 2UL;
        return (nuint)Math.Max(65536UL, total);
    }
}

/// <summary>
/// Small ImGui inspector binding helpers for Bring Engine unmanaged math &amp; fixed-string types.
/// </summary>
public static class ImGuiFieldHelpers
{
    public static bool DragVec3(string label, ref Vec3 v, float speed = 0.05f, float min = 0f, float max = 0f)
    {
        Vector3 n = new Vector3(v.X, v.Y, v.Z);
        if (ImGui.DragFloat3(label, ref n, speed, min, max))
        {
            v = new Vec3(n.X, n.Y, n.Z);
            return true;
        }

        return false;
    }

    public static bool DragVec2(string label, ref Vec2 v, float speed = 0.05f, float min = 0f, float max = 0f)
    {
        Vector2 n = new Vector2(v.X, v.Y);
        if (ImGui.DragFloat2(label, ref n, speed, min, max))
        {
            v = new Vec2(n.X, n.Y);
            return true;
        }

        return false;
    }

    public static bool DragVec4(string label, ref Vec4 v, float speed = 0.01f, float min = 0f, float max = 0f)
    {
        Vector4 n = new Vector4(v.X, v.Y, v.Z, v.W);
        if (ImGui.DragFloat4(label, ref n, speed, min, max))
        {
            v = new Vec4(n.X, n.Y, n.Z, n.W);
            return true;
        }

        return false;
    }

    public static bool EditColor4(string label, ref ColorF c)
    {
        Vector4 n = new Vector4(c.R, c.G, c.B, c.A);
        if (ImGui.ColorEdit4(label, ref n))
        {
            c = new ColorF(n.X, n.Y, n.Z, n.W);
            return true;
        }

        return false;
    }

    public static bool EditColor3(string label, ref ColorF c)
    {
        Vector3 n = new Vector3(c.R, c.G, c.B);
        if (ImGui.ColorEdit3(label, ref n))
        {
            c = new ColorF(n.X, n.Y, n.Z, c.A);
            return true;
        }

        return false;
    }

    public static bool InputFixed64(string label, ref FixedString64 text)
    {
        string s = text.Length > 0 ? text.ToString() : string.Empty;
        if (ImGui.InputText(label, ref s, 60))
        {
            text = FixedString64.From(s);
            return true;
        }

        return false;
    }

    public static bool InputFixed256(string label, ref FixedString256 text)
    {
        string s = text.Length > 0 ? text.ToString() : string.Empty;
        if (ImGui.InputText(label, ref s, 250))
        {
            text = FixedString256.From(s);
            return true;
        }

        return false;
    }

    public static bool CheckboxByte(string label, ref byte flag)
    {
        bool b = flag != 0;
        if (ImGui.Checkbox(label, ref b))
        {
            flag = (byte)(b ? 1 : 0);
            return true;
        }

        return false;
    }

    public static void TextDisabledUnformatted(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }

    public static string SanitizeImGuiLabel(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (!text.Contains("##", StringComparison.Ordinal))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length + 4);
        bool prevHash = false;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '#')
            {
                if (prevHash)
                {
                    sb.Append(' ');
                }

                sb.Append('#');
                prevHash = true;
            }
            else
            {
                sb.Append(ch);
                prevHash = false;
            }
        }

        return sb.ToString();
    }

    public static unsafe bool EditLayerMask(string label, ref uint mask, out bool committed)
    {
        uint val = mask;
        bool changed = ImGui.InputScalar(
            label,
            ImGuiDataType.U32,
            &val,
            null,
            null,
            "%08X",
            ImGuiInputTextFlags.CharsHexadecimal | ImGuiInputTextFlags.CharsUppercase);
        committed = ImGui.IsItemDeactivatedAfterEdit();
        if (changed)
        {
            mask = val == 0u ? 1u : val;
            return true;
        }

        return false;
    }

    public static uint PackRgba(byte r, byte g, byte b, byte a = 255)
    {
        return (uint)r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);
    }
}
