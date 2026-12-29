using System;
using System.IO;
using BringEngine.Assets.Data;

namespace BringEditor.Sdk;

/// <summary>
/// Host services passed to BringEditor plugin callbacks for project paths, console logging,
/// scene/asset refreshes, asset opening, and Undo snapshot coordination.
/// </summary>
public sealed class EditorPluginContext
{
    private readonly Action<string>? _logInfo;
    private readonly Action<string>? _logWarn;
    private readonly Action<string>? _logError;
    private readonly Action? _requestSceneRefresh;
    private readonly Action? _requestAssetBrowserRefresh;
    private readonly Action<string>? _openAsset;
    private readonly Action<string>? _pushUndoSnapshot;

    public string ProjectRoot
    {
        get;
    }

    public string AssetsRoot
    {
        get;
    }

    public string RawAssetsRoot
    {
        get;
    }

    public EditorPluginContext(
        string projectRoot,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null,
        Action<string>? logError = null,
        Action? requestSceneRefresh = null,
        Action? requestAssetBrowserRefresh = null,
        Action<string>? openAsset = null,
        Action<string>? pushUndoSnapshot = null,
        string? assetsRoot = null,
        string? rawAssetsRoot = null)
    {
        ProjectRoot = string.IsNullOrWhiteSpace(projectRoot)
            ? string.Empty
            : Path.GetFullPath(projectRoot);
        AssetsRoot = !string.IsNullOrWhiteSpace(assetsRoot)
            ? Path.GetFullPath(assetsRoot)
            : (string.IsNullOrEmpty(ProjectRoot) ? string.Empty : Path.Combine(ProjectRoot, "assets"));
        RawAssetsRoot = !string.IsNullOrWhiteSpace(rawAssetsRoot)
            ? Path.GetFullPath(rawAssetsRoot)
            : (string.IsNullOrEmpty(ProjectRoot) ? string.Empty : Path.Combine(ProjectRoot, "raw_assets"));

        _logInfo = logInfo;
        _logWarn = logWarn;
        _logError = logError;
        _requestSceneRefresh = requestSceneRefresh;
        _requestAssetBrowserRefresh = requestAssetBrowserRefresh;
        _openAsset = openAsset;
        _pushUndoSnapshot = pushUndoSnapshot;
    }

    public void LogInfo(string message)
    {
        _logInfo?.Invoke(message ?? string.Empty);
    }

    public void LogWarn(string message)
    {
        _logWarn?.Invoke(message ?? string.Empty);
    }

    public void LogError(string message)
    {
        _logError?.Invoke(message ?? string.Empty);
    }

    public void RequestSceneRefresh()
    {
        _requestSceneRefresh?.Invoke();
    }

    public void RequestAssetBrowserRefresh()
    {
        _requestAssetBrowserRefresh?.Invoke();
    }

    public void OpenAsset(string relativePath)
    {
        if (!string.IsNullOrWhiteSpace(relativePath))
        {
            _openAsset?.Invoke(relativePath);
        }
    }

    public void PushUndoSnapshot(string label)
    {
        _pushUndoSnapshot?.Invoke(label ?? string.Empty);
    }

    public bool TryResolveProjectPath(string relativeOrAbsolutePath, out string fullPath)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolutePath))
        {
            fullPath = string.Empty;
            return false;
        }

        return BringProjectSystem.TryResolveProjectPath(ProjectRoot, relativeOrAbsolutePath.AsSpan(), out fullPath);
    }
}
