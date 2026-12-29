using System;

namespace BringEditor.Sdk;

/// <summary>
/// Per-open-document context passed to custom asset editor callbacks registered via
/// <see cref="EditorPluginRegistry.RegisterAssetEditor"/>.
/// </summary>
public sealed class EditorAssetEditorContext
{
    private readonly Action<bool>? _onNotifyModified;

    public string FilePath
    {
        get;
    }

    public string RelativePath
    {
        get;
    }

    public EditorPluginContext Editor
    {
        get;
    }

    public bool IsDirty
    {
        get; set;
    }

    public string? LastError
    {
        get; private set;
    }

    public EditorAssetEditorContext(
        string filePath,
        string relativePath,
        EditorPluginContext editor,
        Action<bool>? onNotifyModified = null)
    {
        FilePath = filePath ?? string.Empty;
        RelativePath = relativePath ?? string.Empty;
        Editor = editor ?? throw new ArgumentNullException(nameof(editor));
        _onNotifyModified = onNotifyModified;
    }

    public void NotifyModified(bool commitUndo = false)
    {
        IsDirty = true;
        _onNotifyModified?.Invoke(commitUndo);
    }

    public void SetError(string? error)
    {
        LastError = string.IsNullOrWhiteSpace(error) ? null : error;
    }
}

/// <summary>
/// Delegate-based contract for custom game asset editors (e.g. <c>.quest.json</c>, <c>.dialogue.json</c>)
/// integrating load, save, dirty state, ImGui drawing, and optional Undo/Redo snapshots with BringEditor.
/// </summary>
public sealed class EditorAssetEditorCallbacks
{
    public string DisplayName { get; init; } = string.Empty;

    public Func<EditorAssetEditorContext, string, bool>? OnLoad
    {
        get; init;
    }

    public Func<EditorAssetEditorContext, string, bool>? OnSave
    {
        get; init;
    }

    public Func<bool>? IsDirty
    {
        get; init;
    }

    public Action<EditorAssetEditorContext>? OnDraw
    {
        get; init;
    }

    public Func<byte[]?>? CaptureUndoSnapshot
    {
        get; init;
    }

    public Action<byte[]>? RestoreUndoSnapshot
    {
        get; init;
    }

    public Action? OnClose
    {
        get; init;
    }
}
