using System;
using System.Collections.Generic;

namespace BringEditor.Sdk;

public sealed class EditorPluginWindowRegistration
{
    public string PluginId
    {
        get;
    }

    public string Id
    {
        get;
    }

    public string Title
    {
        get;
    }

    public string MenuPath
    {
        get;
    }

    public Action<EditorPluginContext> OnDraw
    {
        get;
    }

    public bool DefaultOpen
    {
        get;
    }

    public EditorPluginWindowRegistration(
        string pluginId,
        string id,
        string title,
        string menuPath,
        Action<EditorPluginContext> onDraw,
        bool defaultOpen)
    {
        PluginId = pluginId;
        Id = id;
        Title = title;
        MenuPath = menuPath;
        OnDraw = onDraw;
        DefaultOpen = defaultOpen;
    }
}

public sealed class EditorPluginMarkerInspectorRegistration
{
    public string PluginId
    {
        get;
    }

    public string MarkerKind
    {
        get;
    }

    public Func<EditorMarkerInspectorContext, bool> OnDraw
    {
        get;
    }

    public EditorPluginMarkerInspectorRegistration(
        string pluginId,
        string markerKind,
        Func<EditorMarkerInspectorContext, bool> onDraw)
    {
        PluginId = pluginId;
        MarkerKind = markerKind;
        OnDraw = onDraw;
    }
}

public sealed class EditorPluginAssetEditorRegistration
{
    public string PluginId
    {
        get;
    }

    public string Extension
    {
        get;
    }

    public EditorAssetEditorCallbacks Callbacks
    {
        get;
    }

    public EditorPluginAssetEditorRegistration(
        string pluginId,
        string extension,
        EditorAssetEditorCallbacks callbacks)
    {
        PluginId = pluginId;
        Extension = extension;
        Callbacks = callbacks;
    }
}

public sealed class EditorPluginSceneGizmoRegistration
{
    public string PluginId
    {
        get;
    }

    public string Id
    {
        get;
    }

    public Action<EditorViewportContext> OnDraw
    {
        get;
    }

    public EditorPluginSceneGizmoRegistration(
        string pluginId,
        string id,
        Action<EditorViewportContext> onDraw)
    {
        PluginId = pluginId;
        Id = id;
        OnDraw = onDraw;
    }
}

public sealed class EditorPluginCommandRegistration
{
    public string PluginId
    {
        get;
    }

    public string Id
    {
        get;
    }

    public string Category
    {
        get;
    }

    public string Label
    {
        get;
    }

    public string ShortcutHint
    {
        get;
    }

    public Action<EditorPluginContext> OnExecute
    {
        get;
    }

    public EditorPluginCommandRegistration(
        string pluginId,
        string id,
        string category,
        string label,
        string shortcutHint,
        Action<EditorPluginContext> onExecute)
    {
        PluginId = pluginId;
        Id = id;
        Category = category;
        Label = label;
        ShortcutHint = shortcutHint;
        OnExecute = onExecute;
    }
}

public sealed class EditorPluginAssetContextActionRegistration
{
    public string PluginId
    {
        get;
    }

    public string Id
    {
        get;
    }

    public string Label
    {
        get;
    }

    public Func<string, bool> CanApply
    {
        get;
    }

    public Action<EditorPluginContext, string> OnExecute
    {
        get;
    }

    public EditorPluginAssetContextActionRegistration(
        string pluginId,
        string id,
        string label,
        Func<string, bool> canApply,
        Action<EditorPluginContext, string> onExecute)
    {
        PluginId = pluginId;
        Id = id;
        Label = label;
        CanApply = canApply;
        OnExecute = onExecute;
    }
}

/// <summary>
/// Registration builder passed to a plugin's <c>public static void Register(EditorPluginRegistry registry)</c>
/// entry point to declare custom dockable windows, marker inspectors, custom asset editors, scene gizmos,
/// command palette actions, and Asset Browser context menu actions.
/// </summary>
public sealed class EditorPluginRegistry
{
    private readonly List<EditorPluginWindowRegistration> _windows = new();
    private readonly List<EditorPluginMarkerInspectorRegistration> _markerInspectors = new();
    private readonly List<EditorPluginAssetEditorRegistration> _assetEditors = new();
    private readonly List<EditorPluginSceneGizmoRegistration> _sceneGizmos = new();
    private readonly List<EditorPluginCommandRegistration> _commands = new();
    private readonly List<EditorPluginAssetContextActionRegistration> _assetContextActions = new();

    public string PluginId
    {
        get;
    }

    public IReadOnlyList<EditorPluginWindowRegistration> Windows => _windows;

    public IReadOnlyList<EditorPluginMarkerInspectorRegistration> MarkerInspectors => _markerInspectors;

    public IReadOnlyList<EditorPluginAssetEditorRegistration> AssetEditors => _assetEditors;

    public IReadOnlyList<EditorPluginSceneGizmoRegistration> SceneGizmos => _sceneGizmos;

    public IReadOnlyList<EditorPluginCommandRegistration> Commands => _commands;

    public IReadOnlyList<EditorPluginAssetContextActionRegistration> AssetContextActions => _assetContextActions;

    public EditorPluginRegistry(string pluginId)
    {
        PluginId = string.IsNullOrWhiteSpace(pluginId)
            ? throw new ArgumentException("Plugin ID must not be empty.", nameof(pluginId))
            : pluginId.Trim();
    }

    public void RegisterWindow(
        string id,
        string title,
        string menuPath,
        Action<EditorPluginContext> onDraw,
        bool defaultOpen = false)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Window id must not be empty.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Window title must not be empty.", nameof(title));
        }

        if (onDraw == null)
        {
            throw new ArgumentNullException(nameof(onDraw));
        }

        _windows.Add(new EditorPluginWindowRegistration(
            PluginId,
            id.Trim(),
            title.Trim(),
            string.IsNullOrWhiteSpace(menuPath) ? title.Trim() : menuPath.Trim(),
            onDraw,
            defaultOpen));
    }

    public void RegisterMarkerInspector(string markerKind, Func<EditorMarkerInspectorContext, bool> onDraw)
    {
        if (string.IsNullOrWhiteSpace(markerKind))
        {
            throw new ArgumentException("Marker kind must not be empty.", nameof(markerKind));
        }

        if (onDraw == null)
        {
            throw new ArgumentNullException(nameof(onDraw));
        }

        _markerInspectors.Add(new EditorPluginMarkerInspectorRegistration(
            PluginId,
            markerKind.Trim(),
            onDraw));
    }

    public void RegisterAssetEditor(string extension, EditorAssetEditorCallbacks callbacks)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            throw new ArgumentException("Asset extension must not be empty.", nameof(extension));
        }

        if (callbacks == null)
        {
            throw new ArgumentNullException(nameof(callbacks));
        }

        string normalizedExt = NormalizeExtension(extension);
        _assetEditors.Add(new EditorPluginAssetEditorRegistration(
            PluginId,
            normalizedExt,
            callbacks));
    }

    public void RegisterSceneGizmo(string id, Action<EditorViewportContext> onDraw)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Scene gizmo id must not be empty.", nameof(id));
        }

        if (onDraw == null)
        {
            throw new ArgumentNullException(nameof(onDraw));
        }

        _sceneGizmos.Add(new EditorPluginSceneGizmoRegistration(
            PluginId,
            id.Trim(),
            onDraw));
    }

    public void RegisterCommand(
        string id,
        string category,
        string label,
        string shortcutHint,
        Action<EditorPluginContext> onExecute)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Command id must not be empty.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(label))
        {
            throw new ArgumentException("Command label must not be empty.", nameof(label));
        }

        if (onExecute == null)
        {
            throw new ArgumentNullException(nameof(onExecute));
        }

        _commands.Add(new EditorPluginCommandRegistration(
            PluginId,
            id.Trim(),
            string.IsNullOrWhiteSpace(category) ? "Plugin" : category.Trim(),
            label.Trim(),
            shortcutHint ?? string.Empty,
            onExecute));
    }

    public void RegisterAssetContextAction(
        string id,
        string label,
        Func<string, bool> canApply,
        Action<EditorPluginContext, string> onExecute)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Asset context action id must not be empty.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(label))
        {
            throw new ArgumentException("Asset context action label must not be empty.", nameof(label));
        }

        if (canApply == null)
        {
            throw new ArgumentNullException(nameof(canApply));
        }

        if (onExecute == null)
        {
            throw new ArgumentNullException(nameof(onExecute));
        }

        _assetContextActions.Add(new EditorPluginAssetContextActionRegistration(
            PluginId,
            id.Trim(),
            label.Trim(),
            canApply,
            onExecute));
    }

    public static string NormalizeExtension(string extension)
    {
        string trimmed = extension.Trim();
        if (trimmed.Length > 0 && trimmed[0] != '.')
        {
            return "." + trimmed;
        }

        return trimmed;
    }
}
