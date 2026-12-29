using System;
using System.Collections.Generic;
using System.Numerics;
using BringEngine.Assets.Data;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using Hexa.NET.ImGui;

namespace BringEditor.Sdk;

/// <summary>
/// Active selection category inside BringEditor's Level viewport.
/// </summary>
public enum EditorSelectedKind : byte
{
    None = 0,
    Object = 1,
    Collider = 2,
    Marker = 3,
}

/// <summary>
/// Read-only snapshot of a level marker and its typed properties provided to scene gizmo plugins.
/// </summary>
public readonly struct EditorSceneMarkerInfo
{
    public readonly int SceneIndex;
    public readonly int MarkerIndex;
    public readonly bool IsSelected;
    public readonly LevelMarkerData Marker;
    public readonly ReadOnlyMemory<LevelPropertyData> Properties;

    public string Name => Marker.Name.Length > 0 ? Marker.Name.ToString() : string.Empty;

    public string Kind => Marker.KindText.Length > 0 ? Marker.KindText.ToString() : string.Empty;

    public EditorSceneMarkerInfo(
        int sceneIndex,
        int markerIndex,
        bool isSelected,
        in LevelMarkerData marker,
        ReadOnlyMemory<LevelPropertyData> properties)
    {
        SceneIndex = sceneIndex;
        MarkerIndex = markerIndex;
        IsSelected = isSelected;
        Marker = marker;
        Properties = properties;
    }

    public float GetFloat(string key, float defaultValue = 0f)
    {
        if (TryFindProperty(key, out LevelPropertyData prop))
        {
            if (prop.Kind == LevelPropertyKind.Float && float.IsFinite(prop.FloatValue))
            {
                return prop.FloatValue;
            }

            if (prop.Kind == LevelPropertyKind.Int || prop.Kind == LevelPropertyKind.Bool)
            {
                return prop.IntValue;
            }
        }

        return defaultValue;
    }

    public int GetInt(string key, int defaultValue = 0)
    {
        if (TryFindProperty(key, out LevelPropertyData prop))
        {
            if (prop.Kind == LevelPropertyKind.Int || prop.Kind == LevelPropertyKind.Bool)
            {
                return prop.IntValue;
            }

            if (prop.Kind == LevelPropertyKind.Float && float.IsFinite(prop.FloatValue))
            {
                return (int)prop.FloatValue;
            }
        }

        return defaultValue;
    }

    public bool GetBool(string key, bool defaultValue = false)
    {
        if (TryFindProperty(key, out LevelPropertyData prop))
        {
            if (prop.Kind == LevelPropertyKind.Bool || prop.Kind == LevelPropertyKind.Int)
            {
                return prop.IntValue != 0;
            }

            if (prop.Kind == LevelPropertyKind.Float)
            {
                return prop.FloatValue != 0f;
            }
        }

        return defaultValue;
    }

    public string GetString(string key, string defaultValue = "")
    {
        if (TryFindProperty(key, out LevelPropertyData prop) && prop.Kind == LevelPropertyKind.String)
        {
            return prop.StringValue.Length > 0 ? prop.StringValue.ToString() : string.Empty;
        }

        return defaultValue;
    }

    private bool TryFindProperty(string key, out LevelPropertyData property)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            ReadOnlySpan<LevelPropertyData> span = Properties.Span;
            StringId hash = StringId.Hash(key);
            for (int i = 0; i < span.Length; i++)
            {
                LevelPropertyData p = span[i];
                if (p.KeyText.Length > 0)
                {
                    if (string.Equals(p.KeyText.ToString(), key, StringComparison.Ordinal))
                    {
                        property = p;
                        return true;
                    }
                }
                else if (p.Key == hash)
                {
                    property = p;
                    return true;
                }
            }
        }

        property = default;
        return false;
    }
}

/// <summary>
/// Viewport camera, selection, and ImGui draw-list context passed to custom scene gizmo callbacks
/// registered via <see cref="EditorPluginRegistry.RegisterSceneGizmo"/>.
/// </summary>
public readonly unsafe struct EditorViewportContext
{
    private const float NearClipW = 0.05f;

    public readonly Mat4 ViewProjMatrix;
    public readonly Vec3 CameraPosition;
    public readonly Vector2 ViewportMin;
    public readonly Vector2 ViewportSize;
    public readonly ImDrawListPtr DrawList;
    public readonly bool Is2DMode;
    public readonly EditorSelectedKind SelectedKind;
    public readonly int SelectedSceneIndex;
    public readonly int SelectedIndex;
    public readonly bool HasSelectedObject;
    public readonly LevelObjectData SelectedObject;
    public readonly bool HasSelectedMarker;
    public readonly LevelMarkerData SelectedMarker;
    public readonly IReadOnlyList<EditorSceneMarkerInfo> Markers;
    public readonly EditorPluginContext Editor;

    public EditorViewportContext(
        in Mat4 viewProjMatrix,
        Vec3 cameraPosition,
        Vector2 viewportMin,
        Vector2 viewportSize,
        ImDrawListPtr drawList,
        EditorPluginContext editor,
        bool is2DMode = false,
        EditorSelectedKind selectedKind = EditorSelectedKind.None,
        int selectedSceneIndex = -1,
        int selectedIndex = -1,
        bool hasSelectedObject = false,
        in LevelObjectData selectedObject = default,
        bool hasSelectedMarker = false,
        in LevelMarkerData selectedMarker = default,
        IReadOnlyList<EditorSceneMarkerInfo>? markers = null)
    {
        ViewProjMatrix = viewProjMatrix;
        CameraPosition = cameraPosition;
        ViewportMin = viewportMin;
        ViewportSize = viewportSize;
        DrawList = drawList;
        Editor = editor ?? throw new ArgumentNullException(nameof(editor));
        Is2DMode = is2DMode;
        SelectedKind = selectedKind;
        SelectedSceneIndex = selectedSceneIndex;
        SelectedIndex = selectedIndex;
        HasSelectedObject = hasSelectedObject;
        SelectedObject = selectedObject;
        HasSelectedMarker = hasSelectedMarker;
        SelectedMarker = selectedMarker;
        Markers = markers ?? Array.Empty<EditorSceneMarkerInfo>();
    }

    public static uint PackRgba(byte r, byte g, byte b, byte a = 255)
    {
        return (uint)r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);
    }

    public static uint PackColor(ColorF color)
    {
        byte r = (byte)Math.Clamp((int)MathF.Round(color.R * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(color.G * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(color.B * 255f), 0, 255);
        byte a = (byte)Math.Clamp((int)MathF.Round(color.A * 255f), 0, 255);
        return PackRgba(r, g, b, a);
    }

    public bool WorldToScreen(Vec3 worldPos, out Vector2 screenPos)
    {
        return WorldToScreen(worldPos, out screenPos, out _);
    }

    public bool WorldToScreen(Vec3 worldPos, out Vector2 screenPos, out float clipW)
    {
        Vec4 clip = Mat4.TransformVec4(in ViewProjMatrix, new Vec4(worldPos, 1f));
        clipW = clip.W;
        if (!float.IsFinite(clip.W) || clip.W <= NearClipW)
        {
            screenPos = Vector2.Zero;
            return false;
        }

        float invW = 1f / clip.W;
        float ndcX = clip.X * invW;
        float ndcY = clip.Y * invW;
        screenPos = new Vector2(
            ViewportMin.X + (ndcX * 0.5f + 0.5f) * ViewportSize.X,
            ViewportMin.Y + (0.5f - ndcY * 0.5f) * ViewportSize.Y);
        return true;
    }

    public bool TryProjectClippedSegment(Vec3 a, Vec3 b, out Vector2 screenA, out Vector2 screenB)
    {
        Vec4 ca = Mat4.TransformVec4(in ViewProjMatrix, new Vec4(a, 1f));
        Vec4 cb = Mat4.TransformVec4(in ViewProjMatrix, new Vec4(b, 1f));

        bool aIn = float.IsFinite(ca.W) && ca.W >= NearClipW;
        bool bIn = float.IsFinite(cb.W) && cb.W >= NearClipW;
        if (!aIn && !bIn)
        {
            screenA = Vector2.Zero;
            screenB = Vector2.Zero;
            return false;
        }

        if (!aIn)
        {
            float denom = cb.W - ca.W;
            if (MathF.Abs(denom) < 1e-6f)
            {
                screenA = Vector2.Zero;
                screenB = Vector2.Zero;
                return false;
            }

            float t = (NearClipW - ca.W) / denom;
            ca = Vec4.Lerp(ca, cb, t);
        }
        else if (!bIn)
        {
            float denom = ca.W - cb.W;
            if (MathF.Abs(denom) < 1e-6f)
            {
                screenA = Vector2.Zero;
                screenB = Vector2.Zero;
                return false;
            }

            float t = (NearClipW - cb.W) / denom;
            cb = Vec4.Lerp(cb, ca, t);
        }

        float invWa = 1f / ca.W;
        float invWb = 1f / cb.W;
        screenA = new Vector2(
            ViewportMin.X + (ca.X * invWa * 0.5f + 0.5f) * ViewportSize.X,
            ViewportMin.Y + (0.5f - ca.Y * invWa * 0.5f) * ViewportSize.Y);
        screenB = new Vector2(
            ViewportMin.X + (cb.X * invWb * 0.5f + 0.5f) * ViewportSize.X,
            ViewportMin.Y + (0.5f - cb.Y * invWb * 0.5f) * ViewportSize.Y);
        return true;
    }

    public void DrawLine(Vec3 a, Vec3 b, ColorF color, float thickness = 1.5f)
    {
        DrawLine(a, b, PackColor(color), thickness);
    }

    public void DrawLine(Vec3 a, Vec3 b, uint color, float thickness = 1.5f)
    {
        if (DrawList.Handle == null)
        {
            return;
        }

        if (TryProjectClippedSegment(a, b, out Vector2 sa, out Vector2 sb))
        {
            DrawList.AddLine(sa, sb, color, thickness);
        }
    }

    public void DrawWireCircle(
        Vec3 center,
        Vec3 axisU,
        Vec3 axisV,
        float radius,
        uint color,
        float thickness = 1.5f,
        int segments = 24)
    {
        if (DrawList.Handle == null || !float.IsFinite(radius) || radius <= 1e-4f || segments < 4)
        {
            return;
        }

        Vec3 prev = center + axisU * radius;
        for (int i = 1; i <= segments; i++)
        {
            float angle = (DetMath.TwoPi * i) / segments;
            Vec3 cur = center + (axisU * DetMath.Cos(angle) + axisV * DetMath.Sin(angle)) * radius;
            DrawLine(prev, cur, color, thickness);
            prev = cur;
        }
    }

    public void DrawWireCircleXZ(Vec3 center, float radius, ColorF color, float thickness = 1.5f, int segments = 24)
    {
        DrawWireCircleXZ(center, radius, PackColor(color), thickness, segments);
    }

    public void DrawWireCircleXZ(Vec3 center, float radius, uint color, float thickness = 1.5f, int segments = 24)
    {
        DrawWireCircle(center, Vec3.UnitX, Vec3.UnitZ, radius, color, thickness, segments);
    }

    public void DrawWireSphere(Vec3 center, float radius, ColorF color, float thickness = 1.4f, int segments = 24)
    {
        DrawWireSphere(center, radius, PackColor(color), thickness, segments);
    }

    public void DrawWireSphere(Vec3 center, float radius, uint color, float thickness = 1.4f, int segments = 24)
    {
        if (DrawList.Handle == null || !float.IsFinite(radius) || radius <= 1e-4f)
        {
            return;
        }

        DrawWireCircle(center, Vec3.UnitX, Vec3.UnitZ, radius, color, thickness, segments);
        DrawWireCircle(center, Vec3.UnitX, Vec3.UnitY, radius, color, thickness, segments);
        DrawWireCircle(center, Vec3.UnitY, Vec3.UnitZ, radius, color, thickness, segments);
    }

    public void DrawWireBox(Vec3 center, Vec3 halfExtents, ColorF color, float thickness = 1.5f)
    {
        DrawWireBox(center, halfExtents, Quat.Identity, PackColor(color), thickness);
    }

    public void DrawWireBox(Vec3 center, Vec3 halfExtents, uint color, float thickness = 1.5f)
    {
        DrawWireBox(center, halfExtents, Quat.Identity, color, thickness);
    }

    public void DrawWireBox(Vec3 center, Vec3 halfExtents, Quat rotation, ColorF color, float thickness = 1.5f)
    {
        DrawWireBox(center, halfExtents, rotation, PackColor(color), thickness);
    }

    public void DrawWireBox(Vec3 center, Vec3 halfExtents, Quat rotation, uint color, float thickness = 1.5f)
    {
        if (DrawList.Handle == null)
        {
            return;
        }

        Span<Vec3> corners = stackalloc Vec3[8];
        for (int i = 0; i < 8; i++)
        {
            float sx = (i & 1) != 0 ? halfExtents.X : -halfExtents.X;
            float sy = (i & 2) != 0 ? halfExtents.Y : -halfExtents.Y;
            float sz = (i & 4) != 0 ? halfExtents.Z : -halfExtents.Z;
            corners[i] = center + rotation.Rotate(new Vec3(sx, sy, sz));
        }

        DrawLine(corners[0], corners[1], color, thickness);
        DrawLine(corners[1], corners[5], color, thickness);
        DrawLine(corners[5], corners[4], color, thickness);
        DrawLine(corners[4], corners[0], color, thickness);

        DrawLine(corners[2], corners[3], color, thickness);
        DrawLine(corners[3], corners[7], color, thickness);
        DrawLine(corners[7], corners[6], color, thickness);
        DrawLine(corners[6], corners[2], color, thickness);

        DrawLine(corners[0], corners[2], color, thickness);
        DrawLine(corners[1], corners[3], color, thickness);
        DrawLine(corners[5], corners[7], color, thickness);
        DrawLine(corners[4], corners[6], color, thickness);
    }

    public void DrawWireCone(
        Vec3 origin,
        Vec3 direction,
        float length,
        float halfAngleDeg,
        ColorF color,
        float thickness = 1.5f,
        int segments = 20)
    {
        DrawWireCone(origin, direction, length, halfAngleDeg, PackColor(color), thickness, segments);
    }

    public void DrawWireCone(
        Vec3 origin,
        Vec3 direction,
        float length,
        float halfAngleDeg,
        uint color,
        float thickness = 1.5f,
        int segments = 20)
    {
        if (DrawList.Handle == null || !float.IsFinite(length) || length <= 1e-4f)
        {
            return;
        }

        Vec3 dir = direction.LengthSq() > 1e-6f ? direction.Normalized() : Vec3.Forward;
        Vec3 refAxis = DetMath.Abs(dir.Y) < 0.9f ? Vec3.Up : Vec3.Right;
        Vec3 u = Vec3.Cross(dir, refAxis).Normalized();
        Vec3 v = Vec3.Cross(dir, u).Normalized();

        float clampedAngle = Math.Clamp(float.IsFinite(halfAngleDeg) ? halfAngleDeg : 30f, 1f, 85f);
        float radius = DetMath.Tan(clampedAngle * DetMath.Deg2Rad) * length;
        Vec3 baseCenter = origin + dir * length;

        DrawWireCircle(baseCenter, u, v, radius, color, thickness, segments);
        DrawLine(origin, baseCenter + u * radius, color, thickness);
        DrawLine(origin, baseCenter - u * radius, color, thickness);
        DrawLine(origin, baseCenter + v * radius, color, thickness);
        DrawLine(origin, baseCenter - v * radius, color, thickness);
    }

    public void DrawArrow(Vec3 start, Vec3 end, ColorF color, float thickness = 1.8f, float headLength = 0.25f)
    {
        DrawArrow(start, end, PackColor(color), thickness, headLength);
    }

    public void DrawArrow(Vec3 start, Vec3 end, uint color, float thickness = 1.8f, float headLength = 0.25f)
    {
        if (DrawList.Handle == null)
        {
            return;
        }

        Vec3 delta = end - start;
        float len = delta.Length();
        if (!float.IsFinite(len) || len <= 1e-4f)
        {
            return;
        }

        DrawLine(start, end, color, thickness);

        Vec3 dir = delta / len;
        Vec3 refAxis = DetMath.Abs(dir.Y) < 0.9f ? Vec3.Up : Vec3.Right;
        Vec3 sideA = Vec3.Cross(dir, refAxis).Normalized();
        Vec3 sideB = Vec3.Cross(dir, sideA).Normalized();

        float clampedHead = Math.Clamp(headLength, 0.05f, len * 0.45f);
        float wing = clampedHead * 0.45f;
        Vec3 headBase = end - dir * clampedHead;

        DrawLine(end, headBase + sideA * wing, color, thickness);
        DrawLine(end, headBase - sideA * wing, color, thickness);
        DrawLine(end, headBase + sideB * wing, color, thickness);
        DrawLine(end, headBase - sideB * wing, color, thickness);
    }

    public void DrawAxisTriad(Vec3 origin, Quat rotation, float length = 1.0f, float thickness = 1.8f)
    {
        if (DrawList.Handle == null || !float.IsFinite(length) || length <= 1e-4f)
        {
            return;
        }

        float head = Math.Clamp(length * 0.2f, 0.05f, 0.35f);
        DrawArrow(origin, origin + rotation.Rotate(Vec3.UnitX) * length, PackRgba(238, 78, 78, 240), thickness, head);
        DrawArrow(origin, origin + rotation.Rotate(Vec3.UnitY) * length, PackRgba(82, 224, 110, 240), thickness, head);
        DrawArrow(origin, origin + rotation.Rotate(Vec3.UnitZ) * length, PackRgba(80, 155, 248, 240), thickness, head);
    }

    public void DrawLabel(Vec3 worldPos, string text, ColorF color, Vector2 screenOffset = default)
    {
        DrawLabel(worldPos, text, PackColor(color), screenOffset);
    }

    public void DrawLabel(Vec3 worldPos, string text, uint color, Vector2 screenOffset = default)
    {
        if (DrawList.Handle == null || string.IsNullOrEmpty(text))
        {
            return;
        }

        if (WorldToScreen(worldPos, out Vector2 sp))
        {
            Vector2 pos = sp + screenOffset;
            DrawList.AddText(pos + new Vector2(1f, 1f), PackRgba(0, 0, 0, 210), text);
            DrawList.AddText(pos, color, text);
        }
    }
}
