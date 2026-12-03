using System;
using System.Collections.Generic;
using System.Text.Json;
using BringEngine.Core.Memory;

namespace BringEngine.Core.Data;

/// <summary>
/// Key/value entry used to build an immutable <see cref="ContentTable{T}"/> or <see cref="StringTable"/>
/// once at startup or bundle load without managed callback closures.
/// </summary>
public readonly struct ContentEntry<T>
{
    public readonly StringId Id;
    public readonly T Value;

    public ContentEntry(StringId id, T value)
    {
        Id = id;
        Value = value;
    }

    public ContentEntry(ReadOnlySpan<char> key, T value)
    {
        Id = StringId.Hash(key);
        Value = value;
    }
}

/// <summary>
/// Immutable, zero-OOP cold-content lookup table keyed by <see cref="StringId"/>.
/// Build once at startup or level load from definitions (items, quests, skills, dialogue nodes, localization);
/// lookups and indexed reads allocate 0 bytes on the managed GC heap during gameplay and HUD rendering
/// without requiring <c>unsafe</c> pointers or fixed byte buffers for variable-length cold text.
/// </summary>
public readonly struct ContentTable<T>
{
    private readonly T[]? _values;
    private readonly Dictionary<ulong, int>? _indexByKey;

    private ContentTable(T[] values, Dictionary<ulong, int> indexByKey)
    {
        _values = values;
        _indexByKey = indexByKey;
    }

    public static ContentTable<T> Empty => default;

    public int Count => _values != null ? _values.Length : 0;

    public bool IsEmpty => _values == null || _values.Length == 0;

    public ReadOnlySpan<T> Values => _values != null ? _values.AsSpan() : ReadOnlySpan<T>.Empty;

    /// <summary>
    /// Builds an immutable table from key/value entries. Duplicate keys overwrite earlier entries while
    /// preserving dense storage order (last write wins for key lookup).
    /// </summary>
    public static ContentTable<T> Create(ReadOnlySpan<ContentEntry<T>> entries)
    {
        if (entries.IsEmpty)
        {
            return Empty;
        }

        var indexByKey = new Dictionary<ulong, int>(entries.Length);
        var dedupValues = new T[entries.Length];
        int count = 0;

        for (int i = 0; i < entries.Length; i++)
        {
            ulong key = entries[i].Id.Value;
            if (key == 0UL)
            {
                continue;
            }

            if (indexByKey.TryGetValue(key, out int existingIdx))
            {
                dedupValues[existingIdx] = entries[i].Value;
            }
            else
            {
                indexByKey[key] = count;
                dedupValues[count] = entries[i].Value;
                count++;
            }
        }

        if (count == 0)
        {
            return Empty;
        }

        if (count < dedupValues.Length)
        {
            Array.Resize(ref dedupValues, count);
        }

        return new ContentTable<T>(dedupValues, indexByKey);
    }

    /// <summary>
    /// O(1) lookup by <see cref="StringId"/> (0 GC allocations).
    /// </summary>
    public bool TryGet(StringId id, out T value)
    {
        if (id.Value != 0UL && _indexByKey != null && _values != null &&
            _indexByKey.TryGetValue(id.Value, out int idx) && (uint)idx < (uint)_values.Length)
        {
            value = _values[idx];
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>
    /// O(1) lookup by key text (0 GC allocations).
    /// </summary>
    public bool TryGet(ReadOnlySpan<char> key, out T value)
    {
        return TryGet(StringId.Hash(key), out value);
    }

    /// <summary>
    /// O(1) dense index lookup by <see cref="StringId"/> (0 GC allocations). Returns -1 if not found.
    /// </summary>
    public int FindIndex(StringId id)
    {
        if (id.Value != 0UL && _indexByKey != null && _indexByKey.TryGetValue(id.Value, out int idx))
        {
            return idx;
        }

        return -1;
    }

    /// <summary>
    /// O(1) bounds-checked read-only reference access by dense index (0 GC allocations).
    /// </summary>
    public ref readonly T GetByIndex(int index)
    {
        if (_values == null || (uint)index >= (uint)_values.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"ContentTable index out of range [0, {Count}).");
        }

        return ref _values[index];
    }

    public bool ContainsKey(StringId id)
    {
        return id.Value != 0UL && _indexByKey != null && _indexByKey.ContainsKey(id.Value);
    }
}

/// <summary>
/// Immutable, zero-OOP cold string / localization table keyed by <see cref="StringId"/>.
/// Loaded once at startup or language switch (e.g., from a flat JSON object <c>{ "key": "Localized text" }</c>);
/// reading strings via <see cref="Get(StringId, ReadOnlySpan{char})"/> or <see cref="TryGet(StringId, out ReadOnlySpan{char})"/>
/// returns <see cref="ReadOnlySpan{Char}"/> directly into pre-allocated strings with 0 GC allocations per frame,
/// plugging directly into <c>UiSystem.Label</c> and <c>RenderComponentSystem.SetText</c>.
/// </summary>
public readonly struct StringTable
{
    private readonly ContentTable<string> _table;

    private StringTable(ContentTable<string> table)
    {
        _table = table;
    }

    public static StringTable Empty => default;

    public int Count => _table.Count;

    public bool IsEmpty => _table.IsEmpty;

    public static StringTable Create(ReadOnlySpan<ContentEntry<string>> entries)
    {
        return new StringTable(ContentTable<string>.Create(entries));
    }

    /// <summary>
    /// Parses a flat UTF-8 JSON object (<c>{ "hud.controls": "WASD Move", ... }</c>) into an immutable
    /// <see cref="StringTable"/>. Non-string values are ignored safely; malformed JSON throws <see cref="JsonException"/>.
    /// </summary>
    public static StringTable FromJson(ReadOnlySpan<byte> utf8Json)
    {
        // Strip optional UTF-8 BOM before checking empty input
        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
        {
            utf8Json = utf8Json.Slice(3);
        }

        if (utf8Json.IsEmpty)
        {
            return Empty;
        }

        var options = new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        };

        var reader = new Utf8JsonReader(utf8Json, options);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("StringTable JSON root must be a JSON object.");
        }

        var entries = new List<ContentEntry<string>>();
        bool closedRoot = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                closedRoot = true;
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            string? key = reader.GetString();
            if (!reader.Read())
            {
                throw new JsonException("Unexpected end of JSON while reading StringTable property value.");
            }

            if (reader.TokenType == JsonTokenType.String && !string.IsNullOrEmpty(key))
            {
                string val = reader.GetString() ?? string.Empty;
                entries.Add(new ContentEntry<string>(StringId.Hash(key), val));
            }
            else if (reader.TokenType == JsonTokenType.StartObject || reader.TokenType == JsonTokenType.StartArray)
            {
                reader.Skip();
            }
        }

        if (!closedRoot)
        {
            throw new JsonException("Unterminated JSON object in StringTable.");
        }

        if (reader.Read())
        {
            throw new JsonException("Unexpected trailing JSON content after StringTable root object.");
        }

        return entries.Count > 0 ? Create(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(entries)) : Empty;
    }

    /// <summary>
    /// Zero-GC lookup returning a <see cref="ReadOnlySpan{Char}"/> directly into the stored immutable string.
    /// </summary>
    public bool TryGet(StringId id, out ReadOnlySpan<char> text)
    {
        if (_table.TryGet(id, out string? s) && s != null)
        {
            text = s.AsSpan();
            return true;
        }

        text = ReadOnlySpan<char>.Empty;
        return false;
    }

    /// <summary>
    /// Zero-GC lookup by key text returning <see cref="ReadOnlySpan{Char}"/>.
    /// </summary>
    public bool TryGet(ReadOnlySpan<char> key, out ReadOnlySpan<char> text)
    {
        return TryGet(StringId.Hash(key), out text);
    }

    /// <summary>
    /// Zero-GC lookup returning <paramref name="fallback"/> if <paramref name="id"/> is not present.
    /// </summary>
    public ReadOnlySpan<char> Get(StringId id, ReadOnlySpan<char> fallback = default)
    {
        return TryGet(id, out ReadOnlySpan<char> text) ? text : fallback;
    }

    /// <summary>
    /// Zero-GC lookup by key text returning <paramref name="fallback"/> if missing.
    /// </summary>
    public ReadOnlySpan<char> Get(ReadOnlySpan<char> key, ReadOnlySpan<char> fallback = default)
    {
        return TryGet(StringId.Hash(key), out ReadOnlySpan<char> text) ? text : fallback;
    }
}
