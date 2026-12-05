using System;
using System.Numerics;
using BringEngine.Assets.Data;
using BringEngine.Core.Math;
using BringEngine.Simulation.Particles;
using Hexa.NET.ImGui;

namespace BringEditor.Core;

public enum GizmoMode : byte
{
    Translate = 0,
    Rotate = 1,
    Scale = 2,
}

public struct GizmoSettings
{
    public GizmoMode Mode;
    public bool SnapEnabled;
    public float SnapTranslate;
    public float SnapRotateDeg;
    public float SnapScale;
    public bool ShowGrid;
    public bool ShowWireframes;

    public static GizmoSettings Default => new GizmoSettings
    {
        Mode = GizmoMode.Translate,
        SnapEnabled = false,
        SnapTranslate = 0.5f,
        SnapRotateDeg = 15f,
        SnapScale = 0.25f,
        ShowGrid = true,
        ShowWireframes = true,
    };
}

public struct GizmoDragState
{
    public int ActiveAxis; // -1 none, 0=X, 1=Y, 2=Z
    public bool IsDragging;
    public Vector2 DragStartMouse;
    public Vec3 StartPosition;
    public Vec3 StartRotationDeg;
    public Vec3 StartScale;
    public float StartAxisParam;
    public Vec3 DragAxisWorld;
    public Vector2 ScreenAxisDir;
    public float WorldUnitsPerPixel;
}

/// <summary>
/// Pure math &amp; ImGui <see cref="ImDrawListPtr"/> viewport overlays, picking raycasts,
/// and interactive Translate / Rotate / Scale 3D gizmos.
/// </summary>
public static class ViewportGizmos
{
    private const float NearClipW = 0.05f;

    public static bool WorldToScreen(
        Vec3 worldPos,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        out Vector2 screenPos,
        out float clipW)
    {
        Vec4 clip = Mat4.TransformVec4(in viewProj, new Vec4(worldPos, 1f));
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
            vpMin.X + (ndcX * 0.5f + 0.5f) * vpSize.X,
            vpMin.Y + (0.5f - ndcY * 0.5f) * vpSize.Y);
        return true;
    }

    /// <summary>
    /// Projects a 3D line segment to viewport screen coordinates with exact near-plane clipping (<c>clip.W &gt;= NearClipW</c>)
    /// so lines crossing behind the camera never invert or streak across the screen.
    /// </summary>
    public static bool TryProjectClippedSegment(
        Vec3 a,
        Vec3 b,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        out Vector2 sa,
        out Vector2 sb)
    {
        Vec4 ca = Mat4.TransformVec4(in viewProj, new Vec4(a, 1f));
        Vec4 cb = Mat4.TransformVec4(in viewProj, new Vec4(b, 1f));

        bool aIn = ca.W >= NearClipW;
        bool bIn = cb.W >= NearClipW;
        if (!aIn && !bIn)
        {
            sa = Vector2.Zero;
            sb = Vector2.Zero;
            return false;
        }

        if (!aIn)
        {
            float t = (NearClipW - ca.W) / (cb.W - ca.W);
            ca = Vec4.Lerp(ca, cb, t);
        }
        else if (!bIn)
        {
            float t = (NearClipW - cb.W) / (ca.W - cb.W);
            cb = Vec4.Lerp(cb, ca, t);
        }

        float invWa = 1f / ca.W;
        float invWb = 1f / cb.W;
        sa = new Vector2(
            vpMin.X + (ca.X * invWa * 0.5f + 0.5f) * vpSize.X,
            vpMin.Y + (0.5f - ca.Y * invWa * 0.5f) * vpSize.Y);
        sb = new Vector2(
            vpMin.X + (cb.X * invWb * 0.5f + 0.5f) * vpSize.X,
            vpMin.Y + (0.5f - cb.Y * invWb * 0.5f) * vpSize.Y);
        return true;
    }

    public static void ScreenToRay(
        Vector2 mousePos,
        Vector2 vpMin,
        Vector2 vpSize,
        in Mat4 invViewProj,
        out Vec3 origin,
        out Vec3 dir)
    {
        float w = vpSize.X > 1f ? vpSize.X : 1f;
        float h = vpSize.Y > 1f ? vpSize.Y : 1f;
        float ndcX = ((mousePos.X - vpMin.X) / w) * 2f - 1f;
        float ndcY = 1f - ((mousePos.Y - vpMin.Y) / h) * 2f;

        Vec4 nearW = Mat4.TransformVec4(in invViewProj, new Vec4(ndcX, ndcY, 0f, 1f));
        Vec4 farW = Mat4.TransformVec4(in invViewProj, new Vec4(ndcX, ndcY, 1f, 1f));

        Vec3 p0 = new Vec3(nearW.X, nearW.Y, nearW.Z) / (DetMath.Abs(nearW.W) > 1e-6f ? nearW.W : 1f);
        Vec3 p1 = new Vec3(farW.X, farW.Y, farW.Z) / (DetMath.Abs(farW.W) > 1e-6f ? farW.W : 1f);
        origin = p0;
        dir = (p1 - p0).Normalized();
    }

    public static bool RayIntersectsAabb(Vec3 origin, Vec3 dir, Vec3 min, Vec3 max, out float tHit)
    {
        float tMin = 0f;
        float tMax = 1e9f;

        if (!SlabTest(origin.X, dir.X, min.X, max.X, ref tMin, ref tMax) ||
            !SlabTest(origin.Y, dir.Y, min.Y, max.Y, ref tMin, ref tMax) ||
            !SlabTest(origin.Z, dir.Z, min.Z, max.Z, ref tMin, ref tMax))
        {
            tHit = 0f;
            return false;
        }

        tHit = tMin;
        return true;
    }

    private static bool SlabTest(float o, float d, float minVal, float maxVal, ref float tMin, ref float tMax)
    {
        if (DetMath.Abs(d) < 1e-7f)
        {
            return o >= minVal && o <= maxVal;
        }

        float invD = 1f / d;
        float t0 = (minVal - o) * invD;
        float t1 = (maxVal - o) * invD;
        if (t0 > t1)
        {
            float tmp = t0;
            t0 = t1;
            t1 = tmp;
        }

        if (t0 > tMin)
        {
            tMin = t0;
        }

        if (t1 < tMax)
        {
            tMax = t1;
        }

        return tMax >= tMin;
    }

    public static bool RayIntersectsSphere(Vec3 origin, Vec3 dir, Vec3 center, float radius, out float tHit)
    {
        Vec3 oc = origin - center;
        float b = Vec3.Dot(oc, dir);
        float c = Vec3.Dot(oc, oc) - radius * radius;
        float disc = b * b - c;
        if (disc < 0f)
        {
            tHit = 0f;
            return false;
        }

        float sqrtD = DetMath.Sqrt(disc);
        float t = -b - sqrtD;
        if (t < 0f)
        {
            t = -b + sqrtD;
        }

        if (t < 0f)
        {
            tHit = 0f;
            return false;
        }

        tHit = t;
        return true;
    }

    public static float SnapValue(float value, float step)
    {
        if (step <= 1e-5f)
        {
            return value;
        }

        return MathF.Round(value / step) * step;
    }

    public static float PointToSegmentDistanceSq(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-6f)
        {
            return Vector2.DistanceSquared(p, a);
        }

        float t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        Vector2 proj = a + ab * t;
        return Vector2.DistanceSquared(p, proj);
    }

    public static void DrawLine3D(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 a,
        Vec3 b,
        uint color,
        float thickness = 1.0f)
    {
        if (TryProjectClippedSegment(a, b, in viewProj, vpMin, vpSize, out Vector2 sa, out Vector2 sb))
        {
            draw.AddLine(sa, sb, color, thickness);
        }
    }

    public static void DrawGroundGrid(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        int halfExtent = 12,
        float spacing = 1.0f)
    {
        uint minorCol = ImGuiFieldHelpers.PackRgba(95, 108, 128, 58);
        uint majorCol = ImGuiFieldHelpers.PackRgba(120, 138, 165, 95);
        uint xAxisCol = ImGuiFieldHelpers.PackRgba(235, 78, 78, 180);
        uint zAxisCol = ImGuiFieldHelpers.PackRgba(78, 150, 245, 180);

        float extent = halfExtent * spacing;
        for (int i = -halfExtent; i <= halfExtent; i++)
        {
            float coord = i * spacing;
            bool major = (i % 4) == 0;
            uint colX = i == 0 ? xAxisCol : (major ? majorCol : minorCol);
            uint colZ = i == 0 ? zAxisCol : (major ? majorCol : minorCol);
            float thickX = i == 0 ? 1.8f : 1.0f;
            float thickZ = i == 0 ? 1.8f : 1.0f;

            DrawLine3D(draw, in viewProj, vpMin, vpSize, new Vec3(-extent, 0f, coord), new Vec3(extent, 0f, coord), colX, thickX);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, new Vec3(coord, 0f, -extent), new Vec3(coord, 0f, extent), colZ, thickZ);
        }
    }

    public static void DrawAxisTriad(ImDrawListPtr draw, in Mat4 viewMatrix, Vector2 vpMin, Vector2 vpSize)
    {
        Vector2 center = new Vector2(vpMin.X + vpSize.X - 46f, vpMin.Y + 46f);
        const float Len = 26f;

        draw.AddCircleFilled(center, 34f, ImGuiFieldHelpers.PackRgba(16, 20, 28, 165), 24);
        draw.AddCircle(center, 34f, ImGuiFieldHelpers.PackRgba(70, 82, 102, 140), 24, 1f);

        Vec3 vx = Mat4.TransformVector(in viewMatrix, Vec3.UnitX);
        Vec3 vy = Mat4.TransformVector(in viewMatrix, Vec3.UnitY);
        Vec3 vz = Mat4.TransformVector(in viewMatrix, Vec3.UnitZ);

        DrawTriadAxis(draw, center, vx, Len, ImGuiFieldHelpers.PackRgba(240, 80, 80, 255), "X");
        DrawTriadAxis(draw, center, vy, Len, ImGuiFieldHelpers.PackRgba(90, 225, 110, 255), "Y");
        DrawTriadAxis(draw, center, vz, Len, ImGuiFieldHelpers.PackRgba(80, 155, 250, 255), "Z");
    }

    private static void DrawTriadAxis(ImDrawListPtr draw, Vector2 center, Vec3 viewDir, float len, uint col, string label)
    {
        Vector2 tip = center + new Vector2(viewDir.X * len, -viewDir.Y * len);
        draw.AddLine(center, tip, col, 2.0f);
        draw.AddCircleFilled(tip, 3.0f, col, 8);
        draw.AddText(tip + new Vector2(4f, -7f), col, label);
    }

    public static void DrawWireBox(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 center,
        Vec3 halfExtents,
        Quat rot,
        uint color,
        float thickness = 1.5f)
    {
        Span<Vec3> c = stackalloc Vec3[8];
        for (int i = 0; i < 8; i++)
        {
            float sx = (i & 1) != 0 ? halfExtents.X : -halfExtents.X;
            float sy = (i & 2) != 0 ? halfExtents.Y : -halfExtents.Y;
            float sz = (i & 4) != 0 ? halfExtents.Z : -halfExtents.Z;
            c[i] = center + rot.Rotate(new Vec3(sx, sy, sz));
        }

        // Bottom 4 edges (y-)
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[0], c[1], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[1], c[5], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[5], c[4], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[4], c[0], color, thickness);

        // Top 4 edges (y+)
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[2], c[3], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[3], c[7], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[7], c[6], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[6], c[2], color, thickness);

        // Vertical 4 edges
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[0], c[2], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[1], c[3], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[5], c[7], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[4], c[6], color, thickness);
    }

    public static void DrawWireBoxMatrix(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        in Mat4 worldMatrix,
        float minWorldHalfExtent,
        float halfExtentScale,
        uint color,
        float thickness = 1.5f)
    {
        Vec3 ax = new Vec3(worldMatrix.C0.X, worldMatrix.C0.Y, worldMatrix.C0.Z);
        Vec3 ay = new Vec3(worldMatrix.C1.X, worldMatrix.C1.Y, worldMatrix.C1.Z);
        Vec3 az = new Vec3(worldMatrix.C2.X, worldMatrix.C2.Y, worldMatrix.C2.Z);
        float lx = ax.Length();
        float ly = ay.Length();
        float lz = az.Length();

        Vec3 ex = (lx > 1e-4f ? ax / lx : Vec3.UnitX) * Math.Max(minWorldHalfExtent, lx * halfExtentScale);
        Vec3 ey = (ly > 1e-4f ? ay / ly : Vec3.UnitY) * Math.Max(minWorldHalfExtent, ly * halfExtentScale);
        Vec3 ez = (lz > 1e-4f ? az / lz : Vec3.UnitZ) * Math.Max(minWorldHalfExtent, lz * halfExtentScale);
        Vec3 center = new Vec3(worldMatrix.C3.X, worldMatrix.C3.Y, worldMatrix.C3.Z);

        Span<Vec3> c = stackalloc Vec3[8];
        for (int i = 0; i < 8; i++)
        {
            Vec3 sx = (i & 1) != 0 ? ex : -ex;
            Vec3 sy = (i & 2) != 0 ? ey : -ey;
            Vec3 sz = (i & 4) != 0 ? ez : -ez;
            c[i] = center + sx + sy + sz;
        }

        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[0], c[1], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[1], c[5], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[5], c[4], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[4], c[0], color, thickness);

        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[2], c[3], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[3], c[7], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[7], c[6], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[6], c[2], color, thickness);

        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[0], c[2], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[1], c[3], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[5], c[7], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[4], c[6], color, thickness);
    }

    public static void DrawWireCircle(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 center,
        Vec3 axisU,
        Vec3 axisV,
        float radius,
        uint color,
        float thickness = 1.4f,
        int segments = 24)
    {
        if (radius <= 1e-4f || segments < 4)
        {
            return;
        }

        Vec3 prev = center + axisU * radius;
        for (int i = 1; i <= segments; i++)
        {
            float a = (DetMath.TwoPi * i) / segments;
            Vec3 cur = center + (axisU * DetMath.Cos(a) + axisV * DetMath.Sin(a)) * radius;
            DrawLine3D(draw, in viewProj, vpMin, vpSize, prev, cur, color, thickness);
            prev = cur;
        }
    }

    public static void DrawWireSphere(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 center,
        float radius,
        uint color,
        float thickness = 1.3f)
    {
        DrawWireCircle(draw, in viewProj, vpMin, vpSize, center, Vec3.UnitX, Vec3.UnitZ, radius, color, thickness);
        DrawWireCircle(draw, in viewProj, vpMin, vpSize, center, Vec3.UnitX, Vec3.UnitY, radius, color, thickness);
        DrawWireCircle(draw, in viewProj, vpMin, vpSize, center, Vec3.UnitY, Vec3.UnitZ, radius, color, thickness);
    }

    public static void DrawCollider(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        in LevelColliderData col,
        bool selected)
    {
        uint color = selected
            ? ImGuiFieldHelpers.PackRgba(255, 224, 70, 240)
            : (col.IsTrigger != 0
                ? ImGuiFieldHelpers.PackRgba(245, 168, 55, 195)
                : ImGuiFieldHelpers.PackRgba(80, 232, 130, 195));
        float thick = selected ? 2.2f : 1.3f;

        switch (col.Kind)
        {
            case LevelColliderKind.Box3D:
                DrawWireBox(draw, in viewProj, vpMin, vpSize, col.Center, col.HalfExtents, Quat.Identity, color, thick);
                break;

            case LevelColliderKind.Sphere3D:
                DrawWireSphere(draw, in viewProj, vpMin, vpSize, col.Center, Math.Max(0.05f, col.Radius), color, thick);
                break;

            case LevelColliderKind.Box2D:
                DrawWireBox(draw, in viewProj, vpMin, vpSize, col.Center, new Vec3(col.HalfExtents.X, col.HalfExtents.Y, 0.05f), Quat.Identity, color, thick);
                break;

            case LevelColliderKind.Circle2D:
                DrawWireCircle(draw, in viewProj, vpMin, vpSize, col.Center, Vec3.UnitX, Vec3.UnitY, Math.Max(0.05f, col.Radius), color, thick);
                break;
        }
    }

    public static void DrawEmitterShape(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 origin,
        in VfxPresetData preset)
    {
        uint col = ImGuiFieldHelpers.PackRgba(85, 215, 255, 210);
        switch (preset.Shape)
        {
            case ParticleShape.Point:
                DrawWireSphere(draw, in viewProj, vpMin, vpSize, origin, 0.16f, col, 1.5f);
                break;

            case ParticleShape.Sphere:
                DrawWireSphere(draw, in viewProj, vpMin, vpSize, origin, Math.Max(0.1f, preset.ShapeExtents.X), col, 1.5f);
                break;

            case ParticleShape.Box:
                DrawWireBox(draw, in viewProj, vpMin, vpSize, origin, new Vec3(
                    Math.Max(0.05f, preset.ShapeExtents.X),
                    Math.Max(0.05f, preset.ShapeExtents.Y),
                    Math.Max(0.05f, preset.ShapeExtents.Z)), Quat.Identity, col, 1.5f);
                break;

            case ParticleShape.CircleXZ:
                DrawWireCircle(draw, in viewProj, vpMin, vpSize, origin, Vec3.UnitX, Vec3.UnitZ, Math.Max(0.1f, preset.ShapeExtents.X), col, 1.6f);
                break;

            case ParticleShape.Cone:
            {
                Vec3 dir = preset.BaseDirection.Normalized();
                if (dir.LengthSq() < 1e-6f)
                {
                    dir = Vec3.Up;
                }

                Vec3 u = Vec3.Cross(dir, DetMath.Abs(dir.Y) < 0.9f ? Vec3.Up : Vec3.Right).Normalized();
                Vec3 v = Vec3.Cross(dir, u).Normalized();
                float height = 1.6f;
                float topRadius = Math.Clamp(DetMath.Tan(Math.Min(preset.SpreadAngleRad, 1.35f)) * height, 0.12f, 2.5f);
                float baseRadius = Math.Max(0.05f, preset.ShapeExtents.X * 0.25f);
                Vec3 topCenter = origin + dir * height;

                DrawWireCircle(draw, in viewProj, vpMin, vpSize, origin, u, v, baseRadius, col, 1.4f, 16);
                DrawWireCircle(draw, in viewProj, vpMin, vpSize, topCenter, u, v, topRadius, col, 1.5f, 20);
                DrawLine3D(draw, in viewProj, vpMin, vpSize, origin + u * baseRadius, topCenter + u * topRadius, col, 1.4f);
                DrawLine3D(draw, in viewProj, vpMin, vpSize, origin - u * baseRadius, topCenter - u * topRadius, col, 1.4f);
                DrawLine3D(draw, in viewProj, vpMin, vpSize, origin + v * baseRadius, topCenter + v * topRadius, col, 1.4f);
                DrawLine3D(draw, in viewProj, vpMin, vpSize, origin - v * baseRadius, topCenter - v * topRadius, col, 1.4f);
                break;
            }
        }
    }

    public static void DrawMarkerDiamond(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 pos,
        string label,
        bool selected)
    {
        if (!WorldToScreen(pos, in viewProj, vpMin, vpSize, out Vector2 sp, out _))
        {
            return;
        }

        float r = selected ? 9f : 7f;
        uint fill = selected
            ? ImGuiFieldHelpers.PackRgba(255, 210, 64, 235)
            : ImGuiFieldHelpers.PackRgba(210, 115, 255, 215);
        uint border = ImGuiFieldHelpers.PackRgba(16, 18, 24, 240);

        Vector2 top = new Vector2(sp.X, sp.Y - r);
        Vector2 right = new Vector2(sp.X + r, sp.Y);
        Vector2 bot = new Vector2(sp.X, sp.Y + r);
        Vector2 left = new Vector2(sp.X - r, sp.Y);

        draw.AddQuadFilled(top, right, bot, left, fill);
        draw.AddQuad(top, right, bot, left, border, 1.5f);

        if (!string.IsNullOrEmpty(label))
        {
            Vector2 textPos = new Vector2(sp.X + r + 4f, sp.Y - 7f);
            draw.AddText(textPos + new Vector2(1f, 1f), ImGuiFieldHelpers.PackRgba(0, 0, 0, 200), label);
            draw.AddText(textPos, selected ? ImGuiFieldHelpers.PackRgba(255, 240, 150, 255) : ImGuiFieldHelpers.PackRgba(235, 220, 255, 240), label);
        }
    }

    /// <summary>
    /// Draws and processes an interactive 3D Translate / Rotate / Scale gizmo at <paramref name="position"/>.
    /// Returns <c>true</c> if the transform was modified on this frame; sets <paramref name="commitUndo"/> when a drag finishes.
    /// </summary>
    public static bool ManipulateTransform(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vec3 cameraPos,
        Vector2 vpMin,
        Vector2 vpSize,
        bool viewportHovered,
        in GizmoSettings settings,
        ref GizmoDragState drag,
        ref Vec3 position,
        ref Vec3 rotationDeg,
        ref Vec3 scale,
        out bool commitUndo,
        out bool wantsMouse)
    {
        commitUndo = false;
        wantsMouse = drag.IsDragging;

        if (!WorldToScreen(position, in viewProj, vpMin, vpSize, out Vector2 origin2D, out _))
        {
            if (drag.IsDragging && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                drag.IsDragging = false;
                drag.ActiveAxis = -1;
                commitUndo = true;
            }

            return false;
        }

        float camDist = Math.Max(0.8f, Vec3.Distance(cameraPos, position));
        float axisLen = camDist * 0.18f;
        Vector2 mouse = ImGui.GetMousePos();
        bool lmbDown = ImGui.IsMouseDown(ImGuiMouseButton.Left);
        bool lmbClicked = ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        bool altDown = ImGui.GetIO().KeyAlt;

        Span<Vec3> axes = stackalloc Vec3[3] { Vec3.UnitX, Vec3.UnitY, Vec3.UnitZ };
        Span<uint> baseCols = stackalloc uint[3]
        {
            ImGuiFieldHelpers.PackRgba(238, 72, 72, 245),
            ImGuiFieldHelpers.PackRgba(78, 224, 102, 245),
            ImGuiFieldHelpers.PackRgba(76, 152, 248, 245),
        };
        uint hiCol = ImGuiFieldHelpers.PackRgba(255, 232, 92, 255);

        Span<Vector2> tip2D = stackalloc Vector2[3];
        Span<bool> validAxis = stackalloc bool[3];
        int hoveredAxis = -1;
        float bestDistSq = 12f * 12f;

        for (int a = 0; a < 3; a++)
        {
            validAxis[a] = WorldToScreen(position + axes[a] * axisLen, in viewProj, vpMin, vpSize, out tip2D[a], out _);
            if (validAxis[a] && viewportHovered && !altDown && !drag.IsDragging)
            {
                if ((tip2D[a] - origin2D).Length() < 6f)
                {
                    continue;
                }

                float dSq = PointToSegmentDistanceSq(mouse, origin2D, tip2D[a]);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    hoveredAxis = a;
                }
            }
        }

        if (hoveredAxis >= 0)
        {
            wantsMouse = true;
        }

        // Draw gizmo visuals
        if (settings.Mode == GizmoMode.Rotate)
        {
            float ringRadius = axisLen * 0.85f;
            for (int a = 0; a < 3; a++)
            {
                uint col = (drag.ActiveAxis == a || hoveredAxis == a) ? hiCol : baseCols[a];
                float thick = (drag.ActiveAxis == a || hoveredAxis == a) ? 3.2f : 2.0f;
                Vec3 u = a == 0 ? Vec3.UnitY : Vec3.UnitX;
                Vec3 v = a == 2 ? Vec3.UnitY : Vec3.UnitZ;
                DrawWireCircle(draw, in viewProj, vpMin, vpSize, position, u, v, ringRadius, col, thick, 28);
            }
        }

        for (int a = 0; a < 3; a++)
        {
            if (!validAxis[a])
            {
                continue;
            }

            bool active = drag.ActiveAxis == a || (!drag.IsDragging && hoveredAxis == a);
            uint col = active ? hiCol : baseCols[a];
            float thick = active ? 3.5f : 2.4f;
            draw.AddLine(origin2D, tip2D[a], col, thick);

            Vector2 dir2D = tip2D[a] - origin2D;
            float len2D = dir2D.Length();
            if (len2D > 4f)
            {
                Vector2 n = dir2D / len2D;
                Vector2 perp = new Vector2(-n.Y, n.X);
                if (settings.Mode == GizmoMode.Scale)
                {
                    draw.AddRectFilled(tip2D[a] - new Vector2(4.5f, 4.5f), tip2D[a] + new Vector2(4.5f, 4.5f), col);
                }
                else
                {
                    Vector2 p0 = tip2D[a] + n * 4f;
                    Vector2 p1 = tip2D[a] - n * 9f + perp * 4.5f;
                    Vector2 p2 = tip2D[a] - n * 9f - perp * 4.5f;
                    draw.AddTriangleFilled(p0, p1, p2, col);
                }
            }
        }

        draw.AddCircleFilled(origin2D, 4.5f, ImGuiFieldHelpers.PackRgba(245, 248, 255, 240), 12);

        // Begin drag on hovered axis
        if (!drag.IsDragging && hoveredAxis >= 0 && lmbClicked && !altDown)
        {
            Vector2 delta2D = tip2D[hoveredAxis] - origin2D;
            float rawLen = delta2D.Length();
            if (rawLen >= 6f)
            {
                drag.IsDragging = true;
                drag.ActiveAxis = hoveredAxis;
                drag.DragStartMouse = mouse;
                drag.StartPosition = position;
                drag.StartRotationDeg = rotationDeg;
                drag.StartScale = scale;
                drag.DragAxisWorld = axes[hoveredAxis];
                drag.ScreenAxisDir = delta2D / rawLen;
                drag.WorldUnitsPerPixel = axisLen / rawLen;
                wantsMouse = true;
                return false;
            }
        }

        // Update active drag
        bool changed = false;
        if (drag.IsDragging)
        {
            wantsMouse = true;
            if (!lmbDown)
            {
                drag.IsDragging = false;
                drag.ActiveAxis = -1;
                commitUndo = true;
                return false;
            }

            Vector2 mouseDelta = mouse - drag.DragStartMouse;
            float projectedPx = Vector2.Dot(mouseDelta, drag.ScreenAxisDir);

            if (settings.Mode == GizmoMode.Translate)
            {
                float worldDelta = projectedPx * drag.WorldUnitsPerPixel;
                if (settings.SnapEnabled)
                {
                    worldDelta = SnapValue(worldDelta, settings.SnapTranslate);
                }

                Vec3 nextPos = drag.StartPosition + drag.DragAxisWorld * worldDelta;
                if (!nextPos.Equals(position))
                {
                    position = nextPos;
                    changed = true;
                }
            }
            else if (settings.Mode == GizmoMode.Rotate)
            {
                float degDelta = (mouseDelta.X - mouseDelta.Y) * 0.45f;
                if (settings.SnapEnabled)
                {
                    degDelta = SnapValue(degDelta, settings.SnapRotateDeg);
                }

                Vec3 nextRot = drag.StartRotationDeg;
                if (drag.ActiveAxis == 0)
                {
                    nextRot.X += degDelta;
                }
                else if (drag.ActiveAxis == 1)
                {
                    nextRot.Y += degDelta;
                }
                else if (drag.ActiveAxis == 2)
                {
                    nextRot.Z += degDelta;
                }

                if (!nextRot.Equals(rotationDeg))
                {
                    rotationDeg = nextRot;
                    changed = true;
                }
            }
            else if (settings.Mode == GizmoMode.Scale)
            {
                float scaleDelta = projectedPx * drag.WorldUnitsPerPixel * 0.65f;
                if (settings.SnapEnabled)
                {
                    scaleDelta = SnapValue(scaleDelta, settings.SnapScale);
                }

                Vec3 nextScale = drag.StartScale;
                if (drag.ActiveAxis == 0)
                {
                    nextScale.X = Math.Max(0.05f, drag.StartScale.X + scaleDelta);
                }
                else if (drag.ActiveAxis == 1)
                {
                    nextScale.Y = Math.Max(0.05f, drag.StartScale.Y + scaleDelta);
                }
                else if (drag.ActiveAxis == 2)
                {
                    nextScale.Z = Math.Max(0.05f, drag.StartScale.Z + scaleDelta);
                }

                if (!nextScale.Equals(scale))
                {
                    scale = nextScale;
                    changed = true;
                }
            }
        }

        return changed;
    }
}
