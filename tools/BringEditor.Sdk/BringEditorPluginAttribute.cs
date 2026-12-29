using System;

namespace BringEditor.Sdk;

/// <summary>
/// Declares a game-specific BringEditor plugin entry type inside a plugin assembly.
/// The target <see cref="EntryType"/> must expose a <c>public static void Register(EditorPluginRegistry registry)</c>
/// method and may optionally expose a <c>public static void Unregister()</c> method invoked before unload.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class BringEditorPluginAttribute : Attribute
{
    public Type EntryType
    {
        get;
    }

    public string? DisplayName
    {
        get; set;
    }

    public string? Version
    {
        get; set;
    }

    public string? Author
    {
        get; set;
    }

    public BringEditorPluginAttribute(Type entryType)
    {
        EntryType = entryType ?? throw new ArgumentNullException(nameof(entryType));
    }
}
