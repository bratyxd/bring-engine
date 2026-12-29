using System;
using System.Collections.Generic;
using BringEngine.Assets.Data;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;

namespace BringEditor.Sdk;

/// <summary>
/// Context passed to custom marker inspectors registered via <see cref="EditorPluginRegistry.RegisterMarkerInspector"/>.
/// Provides typed read/write helpers over the selected marker's <see cref="LevelPropertyData"/> slice.
/// </summary>
public sealed class EditorMarkerInspectorContext
{
    private readonly Func<int> _getPropertyCount;
    private readonly Func<int, LevelPropertyData> _getPropertyAt;
    private readonly Action<int, LevelPropertyData> _setPropertyAt;
    private readonly Action<LevelPropertyData> _addProperty;
    private readonly Action<int> _removePropertyAt;

    public int SceneIndex
    {
        get;
    }

    public int MarkerIndex
    {
        get;
    }

    public string Name
    {
        get;
    }

    public string Kind
    {
        get;
    }

    public Vec3 Position
    {
        get;
    }

    public Vec3 RotationEulerDeg
    {
        get;
    }

    public Vec3 Scale
    {
        get;
    }

    public EditorPluginContext Editor
    {
        get;
    }

    public int PropertyCount => _getPropertyCount();

    public bool WasModified
    {
        get; private set;
    }

    public EditorMarkerInspectorContext(
        int sceneIndex,
        int markerIndex,
        in LevelMarkerData marker,
        EditorPluginContext editor,
        Func<int> getPropertyCount,
        Func<int, LevelPropertyData> getPropertyAt,
        Action<int, LevelPropertyData> setPropertyAt,
        Action<LevelPropertyData> addProperty,
        Action<int> removePropertyAt)
    {
        SceneIndex = sceneIndex;
        MarkerIndex = markerIndex;
        Name = marker.Name.Length > 0 ? marker.Name.ToString() : string.Empty;
        Kind = marker.KindText.Length > 0 ? marker.KindText.ToString() : string.Empty;
        Position = marker.Position;
        RotationEulerDeg = marker.RotationEulerDeg;
        Scale = marker.Scale;
        Editor = editor ?? throw new ArgumentNullException(nameof(editor));
        _getPropertyCount = getPropertyCount ?? throw new ArgumentNullException(nameof(getPropertyCount));
        _getPropertyAt = getPropertyAt ?? throw new ArgumentNullException(nameof(getPropertyAt));
        _setPropertyAt = setPropertyAt ?? throw new ArgumentNullException(nameof(setPropertyAt));
        _addProperty = addProperty ?? throw new ArgumentNullException(nameof(addProperty));
        _removePropertyAt = removePropertyAt ?? throw new ArgumentNullException(nameof(removePropertyAt));
    }

    /// <summary>
    /// Standalone list-backed constructor for tools and unit tests operating on a single marker's properties.
    /// </summary>
    public EditorMarkerInspectorContext(
        in LevelMarkerData marker,
        List<LevelPropertyData> properties,
        EditorPluginContext editor,
        int sceneIndex = 0,
        int markerIndex = 0)
        : this(
            sceneIndex,
            markerIndex,
            in marker,
            editor,
            () => properties.Count,
            i => properties[i],
            (i, p) => properties[i] = p,
            p => properties.Add(p),
            i => properties.RemoveAt(i))
    {
        if (properties == null)
        {
            throw new ArgumentNullException(nameof(properties));
        }
    }

    public void MarkModified()
    {
        WasModified = true;
    }

    public LevelPropertyData GetPropertyAt(int localIndex)
    {
        return _getPropertyAt(localIndex);
    }

    public bool HasProperty(string key)
    {
        return FindPropertyIndex(key) >= 0;
    }

    public bool TryGetProperty(string key, out LevelPropertyData property)
    {
        int idx = FindPropertyIndex(key);
        if (idx >= 0)
        {
            property = _getPropertyAt(idx);
            return true;
        }

        property = default;
        return false;
    }

    public float GetFloat(string key, float defaultValue = 0f)
    {
        if (!TryGetProperty(key, out LevelPropertyData prop))
        {
            return defaultValue;
        }

        if (prop.Kind == LevelPropertyKind.Float)
        {
            return float.IsFinite(prop.FloatValue) ? prop.FloatValue : defaultValue;
        }

        if (prop.Kind == LevelPropertyKind.Int || prop.Kind == LevelPropertyKind.Bool)
        {
            return prop.IntValue;
        }

        return defaultValue;
    }

    public bool SetFloat(string key, float value)
    {
        if (string.IsNullOrWhiteSpace(key) || !float.IsFinite(value))
        {
            return false;
        }

        int idx = FindPropertyIndex(key);
        if (idx >= 0)
        {
            LevelPropertyData existing = _getPropertyAt(idx);
            if (existing.Kind == LevelPropertyKind.Float && existing.FloatValue == value)
            {
                return false;
            }

            existing.Key = StringId.Hash(key);
            existing.KeyText = FixedString64.From(key);
            existing.Kind = LevelPropertyKind.Float;
            existing.FloatValue = value;
            existing.IntValue = 0;
            existing.StringValue = default;
            _setPropertyAt(idx, existing);
            WasModified = true;
            return true;
        }

        _addProperty(new LevelPropertyData
        {
            Key = StringId.Hash(key),
            KeyText = FixedString64.From(key),
            Kind = LevelPropertyKind.Float,
            FloatValue = value,
        });
        WasModified = true;
        return true;
    }

    public int GetInt(string key, int defaultValue = 0)
    {
        if (!TryGetProperty(key, out LevelPropertyData prop))
        {
            return defaultValue;
        }

        if (prop.Kind == LevelPropertyKind.Int || prop.Kind == LevelPropertyKind.Bool)
        {
            return prop.IntValue;
        }

        if (prop.Kind == LevelPropertyKind.Float && float.IsFinite(prop.FloatValue))
        {
            return (int)prop.FloatValue;
        }

        return defaultValue;
    }

    public bool SetInt(string key, int value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        int idx = FindPropertyIndex(key);
        if (idx >= 0)
        {
            LevelPropertyData existing = _getPropertyAt(idx);
            if (existing.Kind == LevelPropertyKind.Int && existing.IntValue == value)
            {
                return false;
            }

            existing.Key = StringId.Hash(key);
            existing.KeyText = FixedString64.From(key);
            existing.Kind = LevelPropertyKind.Int;
            existing.IntValue = value;
            existing.FloatValue = value;
            existing.StringValue = default;
            _setPropertyAt(idx, existing);
            WasModified = true;
            return true;
        }

        _addProperty(new LevelPropertyData
        {
            Key = StringId.Hash(key),
            KeyText = FixedString64.From(key),
            Kind = LevelPropertyKind.Int,
            IntValue = value,
            FloatValue = value,
        });
        WasModified = true;
        return true;
    }

    public bool GetBool(string key, bool defaultValue = false)
    {
        if (!TryGetProperty(key, out LevelPropertyData prop))
        {
            return defaultValue;
        }

        if (prop.Kind == LevelPropertyKind.Bool || prop.Kind == LevelPropertyKind.Int)
        {
            return prop.IntValue != 0;
        }

        if (prop.Kind == LevelPropertyKind.Float)
        {
            return prop.FloatValue != 0f;
        }

        return defaultValue;
    }

    public bool SetBool(string key, bool value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        int intVal = value ? 1 : 0;
        int idx = FindPropertyIndex(key);
        if (idx >= 0)
        {
            LevelPropertyData existing = _getPropertyAt(idx);
            if (existing.Kind == LevelPropertyKind.Bool && existing.IntValue == intVal)
            {
                return false;
            }

            existing.Key = StringId.Hash(key);
            existing.KeyText = FixedString64.From(key);
            existing.Kind = LevelPropertyKind.Bool;
            existing.IntValue = intVal;
            existing.FloatValue = intVal;
            existing.StringValue = default;
            _setPropertyAt(idx, existing);
            WasModified = true;
            return true;
        }

        _addProperty(new LevelPropertyData
        {
            Key = StringId.Hash(key),
            KeyText = FixedString64.From(key),
            Kind = LevelPropertyKind.Bool,
            IntValue = intVal,
            FloatValue = intVal,
        });
        WasModified = true;
        return true;
    }

    public string GetString(string key, string defaultValue = "")
    {
        if (!TryGetProperty(key, out LevelPropertyData prop))
        {
            return defaultValue;
        }

        if (prop.Kind == LevelPropertyKind.String)
        {
            return prop.StringValue.Length > 0 ? prop.StringValue.ToString() : string.Empty;
        }

        return defaultValue;
    }

    public bool SetString(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        string safeValue = value ?? string.Empty;
        FixedString256 fixedVal = FixedString256.From(safeValue);
        int idx = FindPropertyIndex(key);
        if (idx >= 0)
        {
            LevelPropertyData existing = _getPropertyAt(idx);
            if (existing.Kind == LevelPropertyKind.String &&
                string.Equals(existing.StringValue.ToString(), fixedVal.ToString(), StringComparison.Ordinal))
            {
                return false;
            }

            existing.Key = StringId.Hash(key);
            existing.KeyText = FixedString64.From(key);
            existing.Kind = LevelPropertyKind.String;
            existing.IntValue = 0;
            existing.FloatValue = 0f;
            existing.StringValue = fixedVal;
            _setPropertyAt(idx, existing);
            WasModified = true;
            return true;
        }

        _addProperty(new LevelPropertyData
        {
            Key = StringId.Hash(key),
            KeyText = FixedString64.From(key),
            Kind = LevelPropertyKind.String,
            StringValue = fixedVal,
        });
        WasModified = true;
        return true;
    }

    public bool RemoveProperty(string key)
    {
        int idx = FindPropertyIndex(key);
        if (idx < 0)
        {
            return false;
        }

        _removePropertyAt(idx);
        WasModified = true;
        return true;
    }

    private int FindPropertyIndex(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return -1;
        }

        int count = _getPropertyCount();
        StringId hash = StringId.Hash(key);
        for (int i = 0; i < count; i++)
        {
            LevelPropertyData prop = _getPropertyAt(i);
            if (prop.KeyText.Length > 0)
            {
                if (string.Equals(prop.KeyText.ToString(), key, StringComparison.Ordinal))
                {
                    return i;
                }
            }
            else if (prop.Key == hash)
            {
                return i;
            }
        }

        return -1;
    }
}
