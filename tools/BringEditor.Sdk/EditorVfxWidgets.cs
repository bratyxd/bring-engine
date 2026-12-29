using System;
using System.Numerics;
using BringEngine.Assets.Data;
using BringEngine.Core.Math;
using BringEngine.Simulation.Particles;
using Hexa.NET.ImGui;

namespace BringEditor.Sdk;

/// <summary>
/// Reusable zero-OOP <see cref="ImDrawListPtr"/> VFX authoring widgets shared between BringEditor
/// and third-party game editor plugins via <c>BringEditor.Sdk</c>.
/// </summary>
public static unsafe class EditorVfxWidgets
{
    private const float CurveHandleRadius = 5.5f;
    private const float CurveHitRadiusSq = 10.5f * 10.5f;
    private const float StopHitRadiusX = 9.0f;
    private const float BurstHitRadiusSq = 10.0f * 10.0f;
    private const int CurveSampleCount = 64;
    private const int GradientStripCount = 48;

    private static readonly string[] s_interpModeLabels = { "Linear", "Smooth", "Step" };

    private static float SanitizeFinite(float value, float fallback = 0f)
    {
        return float.IsFinite(value) ? value : fallback;
    }

    private static float ClampFinite(float value, float min, float max, float fallback)
    {
        float safe = float.IsFinite(value) ? value : fallback;
        return Math.Clamp(safe, min, max);
    }

    /// <summary>
    /// Renders an interactive 8-key <see cref="FloatCurve8"/> curve editor with grid canvas,
    /// draggable keyframe diamonds, double-click/button add (up to 8), right-click/button delete (min 1),
    /// interpolation mode selector (<c>Linear</c>/<c>Smooth</c>/<c>Step</c>), quick presets, and selected-key numeric fields.
    /// Returns <see langword="true"/> when <paramref name="curve"/> was modified and sets
    /// <paramref name="commitUndo"/> to <see langword="true"/> on mouse release or discrete edits.
    /// </summary>
    public static bool DrawFloatCurveEditor(
        string id,
        ref FloatCurve8 curve,
        float minVal,
        float maxVal,
        out bool commitUndo,
        Vector2 size = default)
    {
        commitUndo = false;
        bool modified = false;

        float safeMin = float.IsFinite(minVal) ? minVal : 0f;
        float safeMax = float.IsFinite(maxVal) && maxVal > safeMin + 1e-4f ? maxVal : safeMin + 1f;
        float valSpan = safeMax - safeMin;

        // Sanitize curve key count cleanly without mutating unless needed
        int count = Math.Clamp(curve.Count, 0, FloatCurve8.MaxKeys);
        if (count <= 0)
        {
            curve = FloatCurve8.DefaultConstant(Math.Clamp(1f, safeMin, safeMax));
            count = curve.Count;
        }

        ImGui.PushID(id);
        ImGuiStoragePtr storage = ImGui.GetStateStorage();
        uint selId = ImGui.GetID("##sel");
        uint dragId = ImGui.GetID("##drag");
        uint dragModId = ImGui.GetID("##drag_mod");

        int selectedKey = Math.Clamp(storage.GetInt(selId, 0), 0, count - 1);
        int dragKey = storage.GetInt(dragId, -1);
        bool dragModified = storage.GetInt(dragModId, 0) != 0;
        if (dragKey >= count)
        {
            dragKey = -1;
        }

        // Top toolbar: Interp mode | Presets | +Key | -Key
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(3f, 3f));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(5f, 2f));

        for (int m = 0; m < s_interpModeLabels.Length; m++)
        {
            if (m > 0)
            {
                ImGui.SameLine();
            }

            bool isActive = (int)curve.InterpMode == m;
            if (isActive)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, GetAccentColor(0.88f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, GetAccentColor(1.0f));
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.98f, 0.98f, 0.98f, 1f));
            }

            if (ImGui.SmallButton(s_interpModeLabels[m]))
            {
                if (!isActive)
                {
                    curve.InterpMode = (FloatCurveInterpMode)m;
                    modified = true;
                    commitUndo = true;
                }
            }

            if (isActive)
            {
                ImGui.PopStyleColor(3);
            }
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("Presets"))
        {
            ImGui.OpenPopup("##curve_presets");
        }

        if (ImGui.BeginPopup("##curve_presets"))
        {
            float lo = Math.Clamp(0f, safeMin, safeMax);
            float hi = (1f >= safeMin && 1f <= safeMax && 1f > lo + 1e-4f) ? 1f : safeMax;
            float mid = (lo + hi) * 0.5f;

            if (ImGui.MenuItem("Constant"))
            {
                curve = FloatCurve8.DefaultConstant(hi);
                selectedKey = 0;
                modified = true;
                commitUndo = true;
            }

            if (ImGui.MenuItem("Ramp Up"))
            {
                curve = FloatCurve8.DefaultLinear(lo, hi);
                selectedKey = 0;
                modified = true;
                commitUndo = true;
            }

            if (ImGui.MenuItem("Ramp Down"))
            {
                curve = FloatCurve8.DefaultLinear(hi, lo);
                selectedKey = 0;
                modified = true;
                commitUndo = true;
            }

            if (ImGui.MenuItem("Bell"))
            {
                curve = default;
                curve.InterpMode = FloatCurveInterpMode.Smooth;
                curve.SetKey(0, 0f, lo, 0f, 0f);
                curve.SetKey(1, 0.5f, hi, 0f, 0f);
                curve.SetKey(2, 1f, lo, 0f, 0f);
                selectedKey = 1;
                modified = true;
                commitUndo = true;
            }

            if (ImGui.MenuItem("Ease Out"))
            {
                curve = default;
                curve.InterpMode = FloatCurveInterpMode.Smooth;
                curve.SetKey(0, 0f, hi, 0f, 0f);
                curve.SetKey(1, 0.35f, lo + (hi - lo) * 0.58f, -1.2f, -1.2f);
                curve.SetKey(2, 1f, lo, 0f, 0f);
                selectedKey = 0;
                modified = true;
                commitUndo = true;
            }

            if (ImGui.MenuItem("Pulse Peak"))
            {
                curve = default;
                curve.InterpMode = FloatCurveInterpMode.Smooth;
                curve.SetKey(0, 0f, mid, 0f, 2f);
                curve.SetKey(1, 0.2f, hi, 0f, 0f);
                curve.SetKey(2, 1f, lo, 0f, 0f);
                selectedKey = 1;
                modified = true;
                commitUndo = true;
            }

            ImGui.EndPopup();
        }

        count = Math.Clamp(curve.Count, 1, FloatCurve8.MaxKeys);
        selectedKey = Math.Clamp(selectedKey, 0, count - 1);

        ImGui.SameLine();
        ImGui.BeginDisabled(count >= FloatCurve8.MaxKeys);
        if (ImGui.SmallButton("+Key"))
        {
            float insertT = FindBestInsertTime(in curve, count);
            float insertV = Math.Clamp(curve.Evaluate(insertT), safeMin, safeMax);
            if (TryAddCurveKeyTracked(ref curve, insertT, insertV, out int addedIdx))
            {
                count = curve.Count;
                selectedKey = addedIdx;
                modified = true;
                commitUndo = true;
            }
        }

        ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.BeginDisabled(count <= 1);
        if (ImGui.SmallButton("Del"))
        {
            if (curve.RemoveKey(selectedKey))
            {
                count = Math.Max(1, curve.Count);
                selectedKey = Math.Clamp(selectedKey, 0, count - 1);
                dragKey = -1;
                modified = true;
                commitUndo = true;
            }
        }

        ImGui.EndDisabled();
        ImGui.PopStyleVar(2);

        // Interactive Canvas
        float availW = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
        float canvasW = size.X > 1f ? size.X : availW;
        float canvasH = size.Y > 1f ? size.Y : 112f;

        Vector2 canvasMin = ImGui.GetCursorScreenPos();
        Vector2 canvasMax = canvasMin + new Vector2(canvasW, canvasH);
        const float PadL = 28f;
        const float PadR = 8f;
        const float PadT = 8f;
        const float PadB = 16f;
        Vector2 plotMin = new(canvasMin.X + PadL, canvasMin.Y + PadT);
        Vector2 plotMax = new(MathF.Max(plotMin.X + 20f, canvasMax.X - PadR), MathF.Max(plotMin.Y + 20f, canvasMax.Y - PadB));
        float plotW = plotMax.X - plotMin.X;
        float plotH = plotMax.Y - plotMin.Y;

        ImGui.InvisibleButton("##curve_canvas", new Vector2(canvasW, canvasH));
        bool canvasHovered = ImGui.IsItemHovered();
        Vector2 mouse = ImGui.GetMousePos();

        // Hit test keys
        int hoveredKey = -1;
        if (canvasHovered || dragKey >= 0)
        {
            float bestDistSq = CurveHitRadiusSq;
            for (int i = 0; i < count; i++)
            {
                FloatCurveKey k = curve.GetKey(i);
                Vector2 pt = CurveToScreen(k.Time, k.Value, safeMin, valSpan, plotMin, plotW, plotH);
                float dSq = Vector2.DistanceSquared(mouse, pt);
                if (dSq <= bestDistSq)
                {
                    bestDistSq = dSq;
                    hoveredKey = i;
                }
            }
        }

        // Interaction handling
        if (canvasHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            if (hoveredKey >= 0)
            {
                selectedKey = hoveredKey;
                dragKey = hoveredKey;
                dragModified = false;
            }
        }

        if (canvasHovered && hoveredKey < 0 && count < FloatCurve8.MaxKeys && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
        {
            float clickT = Math.Clamp((mouse.X - plotMin.X) / plotW, 0f, 1f);
            float clickV = Math.Clamp(safeMax - ((mouse.Y - plotMin.Y) / plotH) * valSpan, safeMin, safeMax);
            if (TryAddCurveKeyTracked(ref curve, clickT, clickV, out int addedIdx))
            {
                count = curve.Count;
                selectedKey = addedIdx;
                dragKey = -1;
                modified = true;
                commitUndo = true;
            }
        }

        if (canvasHovered && hoveredKey >= 0 && count > 1 && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            if (curve.RemoveKey(hoveredKey))
            {
                count = Math.Max(1, curve.Count);
                selectedKey = Math.Clamp(selectedKey >= hoveredKey ? selectedKey - 1 : selectedKey, 0, count - 1);
                dragKey = -1;
                hoveredKey = -1;
                modified = true;
                commitUndo = true;
            }
        }

        if (dragKey >= 0)
        {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                float newT = Math.Clamp((mouse.X - plotMin.X) / plotW, 0f, 1f);
                float newV = Math.Clamp(safeMax - ((mouse.Y - plotMin.Y) / plotH) * valSpan, safeMin, safeMax);
                FloatCurveKey curK = curve.GetKey(dragKey);
                if (MathF.Abs(curK.Time - newT) > 1e-4f || MathF.Abs(curK.Value - newV) > 1e-4f)
                {
                    curve.SetKey(dragKey, newT, newV, curK.InTangent, curK.OutTangent);
                    dragKey = ReorderCurveKeyTracked(ref curve, dragKey);
                    selectedKey = dragKey;
                    modified = true;
                    dragModified = true;
                }
            }
            else
            {
                if (dragModified)
                {
                    commitUndo = true;
                }

                dragKey = -1;
                dragModified = false;
            }
        }

        // Draw Canvas
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        uint bgCol = PackRgba(20, 23, 29, 245);
        uint borderCol = PackRgba(62, 68, 82, 220);
        uint gridCol = PackRgba(58, 64, 78, 120);
        uint gridZeroCol = PackRgba(90, 98, 116, 175);
        uint textMuted = PackRgba(150, 158, 174, 220);
        uint curveCol = ImGui.GetColorU32(GetAccentColor(1.0f));
        uint fillCol = ImGui.GetColorU32(GetAccentColor(0.16f));

        draw.AddRectFilled(canvasMin, canvasMax, bgCol, 4f);
        draw.AddRect(canvasMin, canvasMax, borderCol, 4f, ImDrawFlags.None, 1f);

        // Grid lines (4 vertical, 4 horizontal)
        for (int gx = 0; gx <= 4; gx++)
        {
            float frac = gx * 0.25f;
            float x = MathF.Round(plotMin.X + frac * plotW);
            draw.AddLine(new Vector2(x, plotMin.Y), new Vector2(x, plotMax.Y), gx == 0 || gx == 4 ? gridZeroCol : gridCol, 1f);
            if (gx == 0 || gx == 2 || gx == 4)
            {
                string lbl = gx == 0 ? "0" : (gx == 2 ? "0.5" : "1");
                Vector2 sz = ImGui.CalcTextSize(lbl);
                float lx = Math.Clamp(x - sz.X * 0.5f, canvasMin.X + 2f, canvasMax.X - sz.X - 2f);
                draw.AddText(new Vector2(lx, plotMax.Y + 1f), textMuted, lbl);
            }
        }

        for (int gy = 0; gy <= 4; gy++)
        {
            float frac = gy * 0.25f;
            float y = MathF.Round(plotMin.Y + frac * plotH);
            draw.AddLine(new Vector2(plotMin.X, y), new Vector2(plotMax.X, y), gy == 0 || gy == 4 ? gridZeroCol : gridCol, 1f);
            if (gy == 0 || gy == 2 || gy == 4)
            {
                float v = safeMax - frac * valSpan;
                string lbl = MathF.Abs(v) >= 10f ? $"{v:0}" : $"{v:0.#}";
                Vector2 sz = ImGui.CalcTextSize(lbl);
                draw.AddText(new Vector2(MathF.Max(canvasMin.X + 2f, plotMin.X - sz.X - 3f), y - sz.Y * 0.5f), textMuted, lbl);
            }
        }

        // Baseline reference for 1.0 if inside range
        if (1f > safeMin + 0.01f && 1f < safeMax - 0.01f)
        {
            float y1 = MathF.Round(plotMin.Y + (1f - (1f - safeMin) / valSpan) * plotH);
            draw.AddLine(new Vector2(plotMin.X, y1), new Vector2(plotMax.X, y1), PackRgba(120, 180, 120, 95), 1f);
        }

        // Sample and render curve + subtle filled area
        draw.PushClipRect(plotMin - new Vector2(1f, 1f), plotMax + new Vector2(1f, 1f), true);
        float baselineY = plotMax.Y;
        Vector2 prevPt = Vector2.Zero;
        for (int s = 0; s <= CurveSampleCount; s++)
        {
            float t = (float)s / CurveSampleCount;
            float v = ClampFinite(curve.Evaluate(t), safeMin, safeMax, safeMin);
            Vector2 pt = CurveToScreen(t, v, safeMin, valSpan, plotMin, plotW, plotH);
            if (s > 0)
            {
                if (curve.InterpMode == FloatCurveInterpMode.Step)
                {
                    Vector2 corner = new(pt.X, prevPt.Y);
                    draw.AddQuadFilled(
                        prevPt,
                        corner,
                        new Vector2(pt.X, baselineY),
                        new Vector2(prevPt.X, baselineY),
                        fillCol);
                    draw.AddLine(prevPt, corner, curveCol, 2.0f);
                    draw.AddLine(corner, pt, curveCol, 2.0f);
                }
                else
                {
                    draw.AddQuadFilled(
                        prevPt,
                        pt,
                        new Vector2(pt.X, baselineY),
                        new Vector2(prevPt.X, baselineY),
                        fillCol);
                    draw.AddLine(prevPt, pt, curveCol, 2.0f);
                }
            }

            prevPt = pt;
        }

        draw.PopClipRect();

        // Draw keyframe diamonds
        for (int i = 0; i < count; i++)
        {
            FloatCurveKey k = curve.GetKey(i);
            Vector2 pt = CurveToScreen(k.Time, k.Value, safeMin, valSpan, plotMin, plotW, plotH);
            bool isSelected = i == selectedKey;
            bool isHovered = i == hoveredKey || i == dragKey;
            float r = isHovered ? CurveHandleRadius + 1.5f : CurveHandleRadius;

            uint innerCol = isSelected
                ? PackRgba(255, 206, 86, 255)
                : (isHovered ? PackRgba(225, 236, 255, 255) : PackRgba(125, 195, 255, 255));
            uint outlineCol = isSelected ? PackRgba(255, 255, 255, 255) : PackRgba(20, 24, 32, 240);

            DrawDiamond(draw, pt, r, innerCol, outlineCol, isSelected ? 1.8f : 1.3f);
        }

        // Hover / drag tooltip
        if (dragKey >= 0)
        {
            FloatCurveKey dk = curve.GetKey(dragKey);
            ImGui.BeginTooltip();
            ImGui.TextUnformatted($"Key #{dragKey}: t={dk.Time:0.000}, val={dk.Value:0.000}");
            ImGui.EndTooltip();
        }
        else if (canvasHovered)
        {
            if (hoveredKey >= 0)
            {
                FloatCurveKey hk = curve.GetKey(hoveredKey);
                ImGui.BeginTooltip();
                ImGui.TextUnformatted($"Key #{hoveredKey}: t={hk.Time:0.000}, val={hk.Value:0.000}\nDrag to move · Right-click to remove");
                ImGui.EndTooltip();
            }
            else
            {
                float hoverT = Math.Clamp((mouse.X - plotMin.X) / plotW, 0f, 1f);
                float hoverV = curve.Evaluate(hoverT);
                ImGui.BeginTooltip();
                ImGui.TextUnformatted($"t={hoverT:0.00}, val={hoverV:0.00}\nDouble-click to add key ({count}/{FloatCurve8.MaxKeys})");
                ImGui.EndTooltip();
            }
        }

        // Selected key numeric controls
        selectedKey = Math.Clamp(selectedKey, 0, count - 1);
        FloatCurveKey selK = curve.GetKey(selectedKey);
        float editT = ClampFinite(selK.Time, 0f, 1f, 0f);
        float editV = ClampFinite(selK.Value, safeMin, safeMax, safeMin);

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4f, 3f));
        float rowAvail = MathF.Max(110f, ImGui.GetContentRegionAvail().X);
        float fieldW = MathF.Max(48f, (rowAvail - 56f) * 0.5f);

        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled($"K{selectedKey}:");
        ImGui.SameLine();

        ImGui.SetNextItemWidth(fieldW);
        if (ImGui.DragFloat("##key_t", ref editT, 0.005f, 0f, 1f, "t %.3f", ImGuiSliderFlags.ClampOnInput))
        {
            float safeT = ClampFinite(editT, 0f, 1f, 0f);
            float safeIn = ClampFinite(selK.InTangent, -12f, 12f, 0f);
            float safeOut = ClampFinite(selK.OutTangent, -12f, 12f, 0f);
            curve.SetKey(selectedKey, safeT, editV, safeIn, safeOut);
            selectedKey = ReorderCurveKeyTracked(ref curve, selectedKey);
            modified = true;
        }

        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            commitUndo = true;
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(fieldW);
        if (ImGui.DragFloat("##key_v", ref editV, MathF.Max(0.005f, valSpan * 0.005f), safeMin, safeMax, "v %.2f", ImGuiSliderFlags.ClampOnInput))
        {
            FloatCurveKey latest = curve.GetKey(selectedKey);
            float safeV = ClampFinite(editV, safeMin, safeMax, safeMin);
            float safeIn = ClampFinite(latest.InTangent, -12f, 12f, 0f);
            float safeOut = ClampFinite(latest.OutTangent, -12f, 12f, 0f);
            curve.SetKey(selectedKey, ClampFinite(latest.Time, 0f, 1f, 0f), safeV, safeIn, safeOut);
            modified = true;
        }

        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            commitUndo = true;
        }

        if (curve.InterpMode == FloatCurveInterpMode.Smooth)
        {
            FloatCurveKey latest = curve.GetKey(selectedKey);
            float inTan = ClampFinite(latest.InTangent, -12f, 12f, 0f);
            float outTan = ClampFinite(latest.OutTangent, -12f, 12f, 0f);
            float tanW = MathF.Max(48f, (rowAvail - 56f) * 0.5f);

            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled("Tan:");
            ImGui.SameLine();

            ImGui.SetNextItemWidth(tanW);
            if (ImGui.DragFloat("##key_in", ref inTan, 0.05f, -12f, 12f, "in %.2f", ImGuiSliderFlags.ClampOnInput))
            {
                float safeIn = ClampFinite(inTan, -12f, 12f, 0f);
                curve.SetKey(selectedKey, ClampFinite(latest.Time, 0f, 1f, 0f), ClampFinite(latest.Value, safeMin, safeMax, safeMin), safeIn, outTan);
                modified = true;
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                commitUndo = true;
            }

            ImGui.SameLine();
            ImGui.SetNextItemWidth(tanW);
            if (ImGui.DragFloat("##key_out", ref outTan, 0.05f, -12f, 12f, "out %.2f", ImGuiSliderFlags.ClampOnInput))
            {
                FloatCurveKey curLatest = curve.GetKey(selectedKey);
                float safeOut = ClampFinite(outTan, -12f, 12f, 0f);
                curve.SetKey(selectedKey, ClampFinite(curLatest.Time, 0f, 1f, 0f), ClampFinite(curLatest.Value, safeMin, safeMax, safeMin), ClampFinite(curLatest.InTangent, -12f, 12f, 0f), safeOut);
                modified = true;
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                commitUndo = true;
            }
        }

        ImGui.PopStyleVar();

        storage.SetInt(selId, selectedKey);
        storage.SetInt(dragId, dragKey);
        storage.SetInt(dragModId, dragModified ? 1 : 0);
        ImGui.PopID();

        return modified;
    }

    /// <summary>
    /// Renders an interactive 8-stop HDR <see cref="ColorGradient8"/> editor with checkerboard alpha backdrop,
    /// HDR-clamped color strip, HDR Bloom highlight edge, draggable bottom stop handles (up to 8),
    /// click-bar to add stop, right-click/button delete (min 2), HDR <see cref="ImGui.ColorEdit4"/> picker,
    /// dedicated HDR Intensity slider (<c>0.0..8.0</c>), and stop time field.
    /// </summary>
    public static bool DrawColorGradientEditor(
        string id,
        ref ColorGradient8 gradient,
        out bool commitUndo,
        Vector2 size = default)
    {
        commitUndo = false;
        bool modified = false;

        int count = Math.Clamp(gradient.Count, 0, ColorGradient8.MaxStops);
        if (count < 2)
        {
            Vec4 c0 = count == 1 ? gradient.GetStop(0).Color : Vec4.One;
            Vec4 c1 = new Vec4(c0.X, c0.Y, c0.Z, 0f);
            gradient = ColorGradient8.DefaultTwoStop(c0, c1);
            count = gradient.Count;
        }

        ImGui.PushID(id);
        ImGuiStoragePtr storage = ImGui.GetStateStorage();
        uint selId = ImGui.GetID("##grad_sel");
        uint dragId = ImGui.GetID("##grad_drag");
        uint dragModId = ImGui.GetID("##grad_drag_mod");

        int selectedStop = Math.Clamp(storage.GetInt(selId, 0), 0, count - 1);
        int dragStop = storage.GetInt(dragId, -1);
        bool dragModified = storage.GetInt(dragModId, 0) != 0;
        if (dragStop >= count)
        {
            dragStop = -1;
        }

        // Top mini toolbar: Presets | +Stop | Del
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(3f, 3f));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(5f, 2f));

        if (ImGui.SmallButton("Presets"))
        {
            ImGui.OpenPopup("##grad_presets");
        }

        if (ImGui.BeginPopup("##grad_presets"))
        {
            if (ImGui.MenuItem("Fire Ember (HDR)"))
            {
                gradient = default;
                gradient.SetStop(0, 0f, new Vec4(3.2f, 2.4f, 0.8f, 1f));
                gradient.SetStop(1, 0.35f, new Vec4(2.0f, 0.7f, 0.12f, 0.95f));
                gradient.SetStop(2, 0.75f, new Vec4(0.85f, 0.15f, 0.04f, 0.55f));
                gradient.SetStop(3, 1f, new Vec4(0.15f, 0.05f, 0.03f, 0f));
                selectedStop = 0;
                modified = true;
                commitUndo = true;
            }

            if (ImGui.MenuItem("Arcane Cyan (HDR)"))
            {
                gradient = default;
                gradient.SetStop(0, 0f, new Vec4(1.2f, 3.0f, 3.5f, 1f));
                gradient.SetStop(1, 0.45f, new Vec4(0.45f, 1.4f, 2.6f, 0.85f));
                gradient.SetStop(2, 1f, new Vec4(0.55f, 0.18f, 1.2f, 0f));
                selectedStop = 0;
                modified = true;
                commitUndo = true;
            }

            if (ImGui.MenuItem("Soft Smoke"))
            {
                gradient = default;
                gradient.SetStop(0, 0f, new Vec4(0.75f, 0.78f, 0.82f, 0f));
                gradient.SetStop(1, 0.2f, new Vec4(0.65f, 0.68f, 0.74f, 0.48f));
                gradient.SetStop(2, 1f, new Vec4(0.40f, 0.43f, 0.48f, 0f));
                selectedStop = 1;
                modified = true;
                commitUndo = true;
            }

            if (ImGui.MenuItem("Fade Out White"))
            {
                gradient = ColorGradient8.DefaultTwoStop(new Vec4(1f, 1f, 1f, 1f), new Vec4(1f, 1f, 1f, 0f));
                selectedStop = 0;
                modified = true;
                commitUndo = true;
            }

            ImGui.EndPopup();
        }

        count = Math.Clamp(gradient.Count, 2, ColorGradient8.MaxStops);
        selectedStop = Math.Clamp(selectedStop, 0, count - 1);

        ImGui.SameLine();
        ImGui.BeginDisabled(count >= ColorGradient8.MaxStops);
        if (ImGui.SmallButton("+Stop"))
        {
            float insertT = FindBestInsertStopTime(in gradient, count);
            Vec4 sampled = gradient.Evaluate(insertT);
            if (TryAddGradientStopTracked(ref gradient, insertT, sampled, out int addedIdx))
            {
                count = gradient.Count;
                selectedStop = addedIdx;
                modified = true;
                commitUndo = true;
            }
        }

        ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.BeginDisabled(count <= 2);
        if (ImGui.SmallButton("Del"))
        {
            if (gradient.RemoveStop(selectedStop))
            {
                count = Math.Max(2, gradient.Count);
                selectedStop = Math.Clamp(selectedStop, 0, count - 1);
                dragStop = -1;
                modified = true;
                commitUndo = true;
            }
        }

        ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.TextDisabled($"({count}/{ColorGradient8.MaxStops})");
        ImGui.PopStyleVar(2);

        // Gradient bar + handle track
        float availW = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
        float totalW = size.X > 1f ? size.X : availW;
        float barH = size.Y > 1f ? MathF.Max(20f, size.Y - 16f) : 26f;
        const float HandleH = 16f;
        float totalH = barH + HandleH;

        Vector2 startMin = ImGui.GetCursorScreenPos();
        Vector2 barMin = new(startMin.X + 4f, startMin.Y);
        Vector2 barMax = new(MathF.Max(barMin.X + 20f, startMin.X + totalW - 4f), startMin.Y + barH);
        float barW = barMax.X - barMin.X;
        float handleTopY = barMax.Y + 2f;

        ImGui.InvisibleButton("##grad_canvas", new Vector2(totalW, totalH));
        bool hovered = ImGui.IsItemHovered();
        Vector2 mouse = ImGui.GetMousePos();

        int hoveredStop = -1;
        if ((hovered && mouse.Y >= barMax.Y - 4f) || dragStop >= 0)
        {
            float bestDist = StopHitRadiusX;
            for (int i = 0; i < count; i++)
            {
                float sx = barMin.X + ClampFinite(gradient.GetStop(i).Time, 0f, 1f, 0f) * barW;
                float dx = MathF.Abs(mouse.X - sx);
                if (dx <= bestDist)
                {
                    bestDist = dx;
                    hoveredStop = i;
                }
            }
        }

        if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            if (hoveredStop >= 0)
            {
                selectedStop = hoveredStop;
                dragStop = hoveredStop;
                dragModified = false;
            }
            else if (mouse.Y <= barMax.Y + 2f && count < ColorGradient8.MaxStops)
            {
                float clickT = Math.Clamp((mouse.X - barMin.X) / barW, 0f, 1f);
                Vec4 col = gradient.Evaluate(clickT);
                if (TryAddGradientStopTracked(ref gradient, clickT, col, out int addedIdx))
                {
                    count = gradient.Count;
                    selectedStop = addedIdx;
                    dragStop = addedIdx;
                    dragModified = true;
                    modified = true;
                }
            }
        }

        if (hovered && hoveredStop >= 0 && count > 2 && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            if (gradient.RemoveStop(hoveredStop))
            {
                count = Math.Max(2, gradient.Count);
                selectedStop = Math.Clamp(selectedStop >= hoveredStop ? selectedStop - 1 : selectedStop, 0, count - 1);
                dragStop = -1;
                hoveredStop = -1;
                modified = true;
                commitUndo = true;
            }
        }

        if (dragStop >= 0)
        {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                float newT = Math.Clamp((mouse.X - barMin.X) / barW, 0f, 1f);
                ColorGradientStop curS = gradient.GetStop(dragStop);
                if (MathF.Abs(curS.Time - newT) > 1e-4f)
                {
                    gradient.SetStop(dragStop, newT, curS.Color);
                    dragStop = ReorderGradientStopTracked(ref gradient, dragStop);
                    selectedStop = dragStop;
                    modified = true;
                    dragModified = true;
                }
            }
            else
            {
                if (dragModified)
                {
                    commitUndo = true;
                }

                dragStop = -1;
                dragModified = false;
            }
        }

        // Draw gradient bar with checkerboard backdrop
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        DrawCheckerboard(draw, barMin, barMax, 6f);

        for (int s = 0; s < GradientStripCount; s++)
        {
            float t0 = (float)s / GradientStripCount;
            float t1 = (float)(s + 1) / GradientStripCount;
            Vec4 c0 = gradient.Evaluate(t0);
            Vec4 c1 = gradient.Evaluate(t1);
            uint u0 = PackHdrClampedRgba(c0);
            uint u1 = PackHdrClampedRgba(c1);

            float x0 = barMin.X + t0 * barW;
            float x1 = barMin.X + t1 * barW;
            draw.AddRectFilledMultiColor(new Vector2(x0, barMin.Y), new Vector2(x1, barMax.Y), u0, u1, u1, u0);

            // Subtle top HDR Bloom indicator bar whenever intensity > 1.05
            float peak = MathF.Max(
                MathF.Max(SanitizeFinite(c0.X), SanitizeFinite(c0.Y)),
                MathF.Max(SanitizeFinite(c0.Z), MathF.Max(SanitizeFinite(c1.X), MathF.Max(SanitizeFinite(c1.Y), SanitizeFinite(c1.Z)))));
            if (float.IsFinite(peak) && peak > 1.05f)
            {
                float glowA = ClampFinite((peak - 1.0f) * 0.45f, 0.25f, 1.0f, 0.25f);
                draw.AddRectFilled(
                    new Vector2(x0, barMin.Y),
                    new Vector2(x1, barMin.Y + 2.5f),
                    PackRgba(255, 224, 110, (byte)(glowA * 255f)));
            }
        }

        draw.AddRect(barMin, barMax, PackRgba(75, 82, 98, 235), 2f, ImDrawFlags.None, 1f);

        // Draw stop handles along bottom
        for (int i = 0; i < count; i++)
        {
            ColorGradientStop st = gradient.GetStop(i);
            float sx = barMin.X + ClampFinite(st.Time, 0f, 1f, 0f) * barW;
            bool isSel = i == selectedStop;
            bool isHov = i == hoveredStop || i == dragStop;

            Vector2 tip = new(sx, barMax.Y);
            Vector2 triL = new(sx - 5f, handleTopY + 4f);
            Vector2 triR = new(sx + 5f, handleTopY + 4f);
            Vector2 boxMin = new(sx - 5.5f, handleTopY + 4f);
            Vector2 boxMax = new(sx + 5.5f, handleTopY + HandleH - 2f);

            uint borderU32 = isSel
                ? PackRgba(255, 255, 255, 255)
                : (isHov ? PackRgba(200, 218, 255, 255) : PackRgba(40, 44, 54, 240));
            uint swatchCol = PackHdrClampedRgba(new Vec4(st.Color.X, st.Color.Y, st.Color.Z, 1f));

            draw.AddTriangleFilled(tip, triR, triL, borderU32);
            draw.AddRectFilled(boxMin, boxMax, swatchCol, 1.5f);
            draw.AddRect(boxMin, boxMax, borderU32, 1.5f, ImDrawFlags.None, isSel ? 1.8f : 1.1f);
        }

        if (hovered && hoveredStop >= 0)
        {
            ColorGradientStop hs = gradient.GetStop(hoveredStop);
            float pk = MathF.Max(hs.Color.X, MathF.Max(hs.Color.Y, hs.Color.Z));
            ImGui.BeginTooltip();
            ImGui.TextUnformatted($"Stop #{hoveredStop}: t={hs.Time:0.00}, HDR={pk:0.00}x\nDrag to move · Right-click to delete");
            ImGui.EndTooltip();
        }
        else if (hovered && mouse.Y <= barMax.Y)
        {
            ImGui.BeginTooltip();
            ImGui.TextUnformatted("Click bar to insert a color stop (gold top edge = HDR > 1.0)");
            ImGui.EndTooltip();
        }

        // Selected stop controls: ColorEdit4 (HDR) + HDR Intensity (0..8) + Time
        selectedStop = Math.Clamp(selectedStop, 0, count - 1);
        ColorGradientStop selS = gradient.GetStop(selectedStop);
        Vector4 editColor = new(
            MathF.Max(0f, SanitizeFinite(selS.Color.X)),
            MathF.Max(0f, SanitizeFinite(selS.Color.Y)),
            MathF.Max(0f, SanitizeFinite(selS.Color.Z)),
            ClampFinite(selS.Color.W, 0f, 1f, 1f));
        float stopTime = ClampFinite(selS.Time, 0f, 1f, 0f);

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4f, 3f));

        // Color picker row
        ImGui.SetNextItemWidth(MathF.Max(80f, ImGui.GetContentRegionAvail().X - 76f));
        ImGuiColorEditFlags colFlags = ImGuiColorEditFlags.Float |
                                       ImGuiColorEditFlags.Hdr |
                                       ImGuiColorEditFlags.AlphaBar |
                                       ImGuiColorEditFlags.AlphaPreviewHalf;
        if (ImGui.ColorEdit4("##stop_col", ref editColor, colFlags))
        {
            Vec4 sanitized = new(
                MathF.Max(0f, SanitizeFinite(editColor.X)),
                MathF.Max(0f, SanitizeFinite(editColor.Y)),
                MathF.Max(0f, SanitizeFinite(editColor.Z)),
                ClampFinite(editColor.W, 0f, 1f, 1f));
            gradient.SetStop(selectedStop, stopTime, sanitized);
            selS = gradient.GetStop(selectedStop);
            modified = true;
        }

        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            commitUndo = true;
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(72f);
        if (ImGui.DragFloat("##stop_t", ref stopTime, 0.005f, 0f, 1f, "t %.2f", ImGuiSliderFlags.ClampOnInput))
        {
            gradient.SetStop(selectedStop, ClampFinite(stopTime, 0f, 1f, 0f), selS.Color);
            selectedStop = ReorderGradientStopTracked(ref gradient, selectedStop);
            selS = gradient.GetStop(selectedStop);
            modified = true;
        }

        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            commitUndo = true;
        }

        // Dedicated HDR Intensity slider (0.0..8.0) scaling RGB cleanly for Bloom.
        // Preserved hue is stored per widget + stop index in ImGuiStorage so multiple editors never collide.
        float safeR = MathF.Max(0f, SanitizeFinite(selS.Color.X));
        float safeG = MathF.Max(0f, SanitizeFinite(selS.Color.Y));
        float safeB = MathF.Max(0f, SanitizeFinite(selS.Color.Z));
        float safeA = ClampFinite(selS.Color.W, 0f, 1f, 1f);
        float peakRgb = MathF.Max(safeR, MathF.Max(safeG, safeB));
        float intensity = ClampFinite(peakRgb, 0f, 8f, 0f);

        ImGui.PushID(selectedStop);
        uint hueSetId = ImGui.GetID("##hdr_hue_set");
        uint hueRId = ImGui.GetID("##hdr_hue_r");
        uint hueGId = ImGui.GetID("##hdr_hue_g");
        uint hueBId = ImGui.GetID("##hdr_hue_b");
        ImGui.PopID();

        if (peakRgb > 1e-4f)
        {
            storage.SetInt(hueSetId, 1);
            storage.SetFloat(hueRId, safeR / peakRgb);
            storage.SetFloat(hueGId, safeG / peakRgb);
            storage.SetFloat(hueBId, safeB / peakRgb);
        }

        ImGui.SetNextItemWidth(MathF.Max(100f, ImGui.GetContentRegionAvail().X));
        if (ImGui.SliderFloat("##hdr_int", ref intensity, 0f, 8f, "HDR Intensity %.2fx", ImGuiSliderFlags.ClampOnInput))
        {
            float clampedInt = ClampFinite(intensity, 0f, 8f, 1f);
            Vector3 hue;
            if (peakRgb > 1e-4f)
            {
                hue = new Vector3(safeR / peakRgb, safeG / peakRgb, safeB / peakRgb);
            }
            else if (storage.GetInt(hueSetId, 0) != 0)
            {
                hue = new Vector3(
                    ClampFinite(storage.GetFloat(hueRId, 1f), 0f, 1f, 1f),
                    ClampFinite(storage.GetFloat(hueGId, 1f), 0f, 1f, 1f),
                    ClampFinite(storage.GetFloat(hueBId, 1f), 0f, 1f, 1f));
            }
            else
            {
                hue = Vector3.One;
            }

            Vec4 scaled = new(hue.X * clampedInt, hue.Y * clampedInt, hue.Z * clampedInt, safeA);
            gradient.SetStop(selectedStop, ClampFinite(selS.Time, 0f, 1f, 0f), scaled);
            modified = true;
        }

        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            commitUndo = true;
        }

        ImGui.PopStyleVar();

        storage.SetInt(selId, selectedStop);
        storage.SetInt(dragId, dragStop);
        storage.SetInt(dragModId, dragModified ? 1 : 0);
        ImGui.PopID();

        return modified;
    }

    /// <summary>
    /// Renders an interactive VFX playback timeline scrubber with elapsed time &amp; 60Hz frame counter,
    /// start-delay / active-duration range shading, clickable/draggable diamond markers for all
    /// <see cref="VfxPresetData.Bursts"/> entries with hover tooltips, and inline Add/Remove burst controls.
    /// </summary>
    public static bool DrawPlaybackTimeline(
        string id,
        float currentTime,
        float duration,
        bool isPlaying,
        ref VfxPresetData preset,
        out float scrubbedTime,
        out bool wasScrubbed,
        out bool burstsModified,
        out bool commitUndo,
        Vector2 size = default)
    {
        scrubbedTime = MathF.Max(0f, float.IsFinite(currentTime) ? currentTime : 0f);
        wasScrubbed = false;
        burstsModified = false;
        commitUndo = false;

        float startDelay = (float.IsFinite(preset.StartDelay) && preset.StartDelay > 0f) ? preset.StartDelay : 0f;
        float presetDur = (float.IsFinite(preset.Duration) && preset.Duration > 0f) ? preset.Duration : 0f;
        int burstCount = Math.Clamp(preset.BurstCount, 0, ParticleBurstEvent.MaxBursts);

        float maxBurstTime = 0f;
        for (int b = 0; b < burstCount; b++)
        {
            float bt = preset.Bursts[b].Time;
            if (float.IsFinite(bt) && bt > maxBurstTime)
            {
                maxBurstTime = bt;
            }
        }

        float baseDur = (float.IsFinite(duration) && duration > 0f)
            ? duration
            : (presetDur > 0f ? startDelay + presetDur : MathF.Max(2.0f, MathF.Max(preset.LifetimeMax * 2f, 2.0f)));
        float displayDuration = MathF.Max(0.5f, MathF.Max(baseDur, startDelay + maxBurstTime + 0.25f));

        ImGui.PushID(id);
        ImGuiStoragePtr storage = ImGui.GetStateStorage();
        uint selBurstId = ImGui.GetID("##tl_sel_burst");
        uint dragBurstId = ImGui.GetID("##tl_drag_burst");
        uint dragBurstModId = ImGui.GetID("##tl_drag_burst_mod");
        uint scrubActiveId = ImGui.GetID("##tl_scrub_active");

        int selectedBurst = storage.GetInt(selBurstId, -1);
        int dragBurst = storage.GetInt(dragBurstId, -1);
        bool dragBurstMod = storage.GetInt(dragBurstModId, 0) != 0;
        bool scrubActive = storage.GetInt(scrubActiveId, 0) != 0;

        if (selectedBurst >= burstCount)
        {
            selectedBurst = burstCount - 1;
        }

        if (dragBurst >= burstCount)
        {
            dragBurst = -1;
        }

        // Compute displayed playhead time within [0..displayDuration]
        float playheadTime;
        if (isPlaying && preset.Looping != 0 && presetDur > 0f && scrubbedTime > startDelay)
        {
            playheadTime = startDelay + ((scrubbedTime - startDelay) % presetDur);
        }
        else if (isPlaying && presetDur <= 0f && displayDuration > 0f)
        {
            playheadTime = scrubbedTime % displayDuration;
        }
        else
        {
            playheadTime = Math.Clamp(scrubbedTime, 0f, displayDuration);
        }

        int frame60 = (int)MathF.Round(scrubbedTime * 60f);

        // Top compact header strip
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(6f, 2f));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(5f, 1.5f));

        Vector4 stateCol = isPlaying ? new Vector4(0.32f, 0.84f, 0.48f, 1f) : new Vector4(0.95f, 0.72f, 0.25f, 1f);
        ImGui.PushStyleColor(ImGuiCol.Text, stateCol);
        ImGui.TextUnformatted(isPlaying ? "PLAY" : "PAUSE");
        ImGui.PopStyleColor();

        ImGui.SameLine();
        ImGui.TextUnformatted($"{scrubbedTime:0.00}s / {displayDuration:0.00}s  ·  F{frame60}");

        ImGui.SameLine();
        ImGui.TextDisabled($"·  Bursts {burstCount}/{ParticleBurstEvent.MaxBursts}");

        float rightBtnsW = 114f;
        float rightX = ImGui.GetCursorPosX() + MathF.Max(6f, ImGui.GetContentRegionAvail().X - rightBtnsW);
        ImGui.SameLine();
        if (rightX > ImGui.GetCursorPosX())
        {
            ImGui.SetCursorPosX(rightX);
        }

        ImGui.BeginDisabled(burstCount >= ParticleBurstEvent.MaxBursts);
        if (ImGui.SmallButton("+Burst"))
        {
            float newT = MathF.Max(0f, playheadTime - startDelay);
            int defCount = preset.InitialBurst > 0 ? preset.InitialBurst : 24;
            preset.Bursts[burstCount] = ParticleBurstEvent.Create(newT, defCount, cycles: 1, interval: 0f, probability: 1f);
            preset.BurstCount = burstCount + 1;
            burstCount = preset.BurstCount;
            selectedBurst = burstCount - 1;
            burstsModified = true;
            commitUndo = true;
        }

        ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.BeginDisabled(selectedBurst < 0 || burstCount <= 0);
        if (ImGui.SmallButton("-Del"))
        {
            RemoveBurstAt(ref preset, selectedBurst);
            burstCount = preset.BurstCount;
            selectedBurst = Math.Clamp(selectedBurst, -1, burstCount - 1);
            dragBurst = -1;
            burstsModified = true;
            commitUndo = true;
        }

        ImGui.EndDisabled();
        ImGui.PopStyleVar(2);

        // Track canvas
        float availW = MathF.Max(140f, ImGui.GetContentRegionAvail().X);
        float trackW = size.X > 1f ? size.X : availW;
        float trackH = size.Y > 1f ? MathF.Max(24f, size.Y - 22f) : 28f;

        Vector2 trackMin = ImGui.GetCursorScreenPos();
        Vector2 trackMax = trackMin + new Vector2(trackW, trackH);
        const float PadX = 8f;
        float innerMinX = trackMin.X + PadX;
        float innerMaxX = MathF.Max(innerMinX + 20f, trackMax.X - PadX);
        float innerW = innerMaxX - innerMinX;
        float diamondY = trackMin.Y + trackH * 0.62f;

        ImGui.InvisibleButton("##tl_track", new Vector2(trackW, trackH));
        bool trackHovered = ImGui.IsItemHovered();
        Vector2 mouse = ImGui.GetMousePos();

        // Hit test burst diamonds
        int hoveredBurst = -1;
        if (trackHovered || dragBurst >= 0)
        {
            float bestDistSq = BurstHitRadiusSq;
            for (int b = 0; b < burstCount; b++)
            {
                float bt = startDelay + MathF.Max(0f, SanitizeFinite(preset.Bursts[b].Time));
                float bx = innerMinX + ClampFinite(bt / displayDuration, 0f, 1f, 0f) * innerW;
                float dSq = Vector2.DistanceSquared(mouse, new Vector2(bx, diamondY));
                if (dSq <= bestDistSq)
                {
                    bestDistSq = dSq;
                    hoveredBurst = b;
                }
            }
        }

        if (trackHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            if (hoveredBurst >= 0)
            {
                selectedBurst = hoveredBurst;
                dragBurst = hoveredBurst;
                dragBurstMod = false;
                scrubActive = false;
            }
            else
            {
                scrubActive = true;
                dragBurst = -1;
            }
        }

        if (trackHovered && hoveredBurst >= 0 && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            RemoveBurstAt(ref preset, hoveredBurst);
            burstCount = preset.BurstCount;
            selectedBurst = Math.Clamp(selectedBurst >= hoveredBurst ? selectedBurst - 1 : selectedBurst, -1, burstCount - 1);
            dragBurst = -1;
            hoveredBurst = -1;
            burstsModified = true;
            commitUndo = true;
        }

        if (dragBurst >= 0)
        {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                float norm = Math.Clamp((mouse.X - innerMinX) / innerW, 0f, 1f);
                float targetAbsT = norm * displayDuration;
                float newRelT = MathF.Max(0f, targetAbsT - startDelay);
                ParticleBurstEvent ev = preset.Bursts[dragBurst];
                if (MathF.Abs(ev.Time - newRelT) > 1e-3f)
                {
                    ev.Time = MathF.Round(newRelT * 100f) * 0.01f;
                    preset.Bursts[dragBurst] = ev;
                    burstsModified = true;
                    dragBurstMod = true;
                }
            }
            else
            {
                if (dragBurstMod)
                {
                    commitUndo = true;
                }

                dragBurst = -1;
                dragBurstMod = false;
            }
        }
        else if (scrubActive)
        {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                float norm = Math.Clamp((mouse.X - innerMinX) / innerW, 0f, 1f);
                scrubbedTime = norm * displayDuration;
                playheadTime = scrubbedTime;
                wasScrubbed = true;
            }
            else
            {
                scrubActive = false;
            }
        }

        // Draw track visuals
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(trackMin, trackMax, PackRgba(18, 21, 27, 235), 4f);

        // StartDelay & Duration shading
        float activeStartX = innerMinX + Math.Clamp(startDelay / displayDuration, 0f, 1f) * innerW;
        float activeEndX = presetDur > 0f
            ? innerMinX + Math.Clamp((startDelay + presetDur) / displayDuration, 0f, 1f) * innerW
            : innerMaxX;

        if (startDelay > 1e-4f && activeStartX > innerMinX)
        {
            draw.AddRectFilled(
                new Vector2(innerMinX, trackMin.Y + 2f),
                new Vector2(activeStartX, trackMax.Y - 2f),
                PackRgba(120, 88, 42, 65),
                2f);
        }

        if (activeEndX > activeStartX)
        {
            draw.AddRectFilled(
                new Vector2(activeStartX, trackMin.Y + 2f),
                new Vector2(activeEndX, trackMax.Y - 2f),
                ImGui.GetColorU32(GetAccentColor(0.16f)),
                2f);
            if (presetDur > 0f)
            {
                draw.AddLine(
                    new Vector2(activeEndX, trackMin.Y + 2f),
                    new Vector2(activeEndX, trackMax.Y - 2f),
                    ImGui.GetColorU32(GetAccentColor(0.65f)),
                    1.2f);
            }
        }

        // Ruler ticks
        float tickStep = ChooseTickStep(displayDuration);
        uint tickCol = PackRgba(92, 100, 118, 175);
        uint labelCol = PackRgba(150, 158, 174, 210);
        for (float t = 0f; t <= displayDuration + 1e-4f; t += tickStep)
        {
            float tx = MathF.Round(innerMinX + Math.Clamp(t / displayDuration, 0f, 1f) * innerW);
            draw.AddLine(new Vector2(tx, trackMin.Y + 1f), new Vector2(tx, trackMin.Y + 7f), tickCol, 1f);
            if (tx + 24f <= trackMax.X)
            {
                draw.AddText(new Vector2(tx + 2f, trackMin.Y + 1f), labelCol, $"{t:0.#}s");
            }
        }

        // Burst event diamond markers
        for (int b = 0; b < burstCount; b++)
        {
            ParticleBurstEvent ev = preset.Bursts[b];
            float bt = startDelay + MathF.Max(0f, SanitizeFinite(ev.Time));
            float bx = innerMinX + ClampFinite(bt / displayDuration, 0f, 1f, 0f) * innerW;
            Vector2 pt = new(bx, diamondY);
            bool isSel = b == selectedBurst;
            bool isHov = b == hoveredBurst || b == dragBurst;

            uint fill = isSel
                ? PackRgba(255, 198, 64, 255)
                : (isHov ? PackRgba(255, 224, 130, 255) : PackRgba(240, 148, 52, 240));
            uint stroke = isSel ? PackRgba(255, 255, 255, 255) : PackRgba(24, 20, 16, 235);
            DrawDiamond(draw, pt, isHov ? 6.5f : 5.5f, fill, stroke, isSel ? 1.8f : 1.2f);
        }

        // Playhead line + cap
        float phX = innerMinX + ClampFinite(playheadTime / displayDuration, 0f, 1f, 0f) * innerW;
        uint phCol = isPlaying ? PackRgba(92, 214, 255, 255) : PackRgba(255, 196, 72, 255);
        draw.AddLine(new Vector2(phX, trackMin.Y + 1f), new Vector2(phX, trackMax.Y - 1f), phCol, 2.0f);
        draw.AddTriangleFilled(
            new Vector2(phX - 4.5f, trackMin.Y + 1f),
            new Vector2(phX + 4.5f, trackMin.Y + 1f),
            new Vector2(phX, trackMin.Y + 7.5f),
            phCol);

        draw.AddRect(trackMin, trackMax, PackRgba(68, 76, 92, 220), 4f, ImDrawFlags.None, 1f);

        // Tooltips
        if (hoveredBurst >= 0 && hoveredBurst < burstCount)
        {
            ParticleBurstEvent ev = preset.Bursts[hoveredBurst];
            ImGui.BeginTooltip();
            string cyclesStr = ev.Cycles <= 0 ? "∞" : ev.Cycles.ToString();
            ImGui.TextUnformatted($"Burst #{hoveredBurst}: t={ev.Time:0.00}s, count={ev.Count}, cycles={cyclesStr}");
            if (ev.Interval > 0f || ev.Probability < 0.999f)
            {
                ImGui.TextDisabled($"interval={ev.Interval:0.00}s, prob={ev.Probability:0.00}");
            }

            ImGui.TextDisabled("Drag to move · Right-click to remove");
            ImGui.EndTooltip();
        }
        else if (trackHovered && !scrubActive)
        {
            float hoverT = Math.Clamp((mouse.X - innerMinX) / innerW, 0f, 1f) * displayDuration;
            ImGui.BeginTooltip();
            ImGui.TextUnformatted($"Scrub to t={hoverT:0.00}s (F{(int)MathF.Round(hoverT * 60f)})");
            ImGui.EndTooltip();
        }

        storage.SetInt(selBurstId, selectedBurst);
        storage.SetInt(dragBurstId, dragBurst);
        storage.SetInt(dragBurstModId, dragBurstMod ? 1 : 0);
        storage.SetInt(scrubActiveId, scrubActive ? 1 : 0);
        ImGui.PopID();

        return wasScrubbed || burstsModified;
    }

    /// <summary>
    /// Renders a flipbook particle atlas preview with crisp <paramref name="columns"/> × <paramref name="rows"/>
    /// grid overlay, cell indices, dimmed unused cells beyond <paramref name="frameCount"/>, and bright
    /// highlight boxes for the active (<paramref name="highlightFrame"/>) and hovered cells.
    /// Returns the hovered frame index (or <c>-1</c> if none).
    /// </summary>
    public static int DrawFlipbookAtlasPreview(
        string id,
        ImTextureID textureId,
        int columns,
        int rows,
        int frameCount,
        int highlightFrame,
        Vector2 uvMin,
        Vector2 uvMax,
        Vector2 size = default)
    {
        int cols = Math.Clamp(columns, 1, 64);
        int rowCount = Math.Clamp(rows, 1, 64);
        int totalCells = cols * rowCount;
        int activeFrames = (frameCount <= 0 || frameCount > totalCells) ? totalCells : frameCount;

        Vector2 safeUvMin = new(
            float.IsFinite(uvMin.X) ? uvMin.X : 0f,
            float.IsFinite(uvMin.Y) ? uvMin.Y : 0f);
        Vector2 safeUvMax = new(
            float.IsFinite(uvMax.X) ? uvMax.X : 1f,
            float.IsFinite(uvMax.Y) ? uvMax.Y : 1f);
        if (safeUvMax.X <= safeUvMin.X || safeUvMax.Y <= safeUvMin.Y)
        {
            safeUvMin = Vector2.Zero;
            safeUvMax = Vector2.One;
        }

        ImGui.PushID(id);
        float availW = MathF.Max(100f, ImGui.GetContentRegionAvail().X);
        float w = size.X > 1f ? size.X : MathF.Min(availW, 240f);
        float h = size.Y > 1f ? size.Y : MathF.Min(w, 160f);

        Vector2 boxMin = ImGui.GetCursorScreenPos();
        Vector2 boxMax = boxMin + new Vector2(w, h);

        ImGui.InvisibleButton("##fb_preview", new Vector2(w, h));
        bool hovered = ImGui.IsItemHovered();
        Vector2 mouse = ImGui.GetMousePos();

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        DrawCheckerboard(draw, boxMin, boxMax, 8f);

        if (textureId.Handle != 0)
        {
            draw.AddImage(new ImTextureRef(null, textureId), boxMin, boxMax, safeUvMin, safeUvMax);
        }
        else
        {
            // Clean dark schematic fallback when no GPU texture is bound (or headless mode)
            draw.AddRectFilled(boxMin, boxMax, PackRgba(24, 28, 36, 190));
        }

        float cellW = w / cols;
        float cellH = h / rowCount;
        int hoveredFrame = -1;

        if (hovered && mouse.X >= boxMin.X && mouse.X < boxMax.X && mouse.Y >= boxMin.Y && mouse.Y < boxMax.Y)
        {
            int hc = Math.Clamp((int)((mouse.X - boxMin.X) / cellW), 0, cols - 1);
            int hr = Math.Clamp((int)((mouse.Y - boxMin.Y) / cellH), 0, rowCount - 1);
            hoveredFrame = hr * cols + hc;
        }

        bool showCellNumbers = cellW >= 18f && cellH >= 15f;
        uint unusedFill = PackRgba(8, 10, 14, 168);
        uint unusedLine = PackRgba(120, 62, 62, 130);
        uint gridLineCol = PackRgba(205, 220, 245, 135);
        uint activeHlFill = ImGui.GetColorU32(GetAccentColor(0.22f));
        uint activeHlBorder = PackRgba(92, 224, 255, 255);
        uint hoverHlBorder = PackRgba(255, 220, 105, 255);

        for (int r = 0; r < rowCount; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int idx = r * cols + c;
                Vector2 cMin = new(boxMin.X + c * cellW, boxMin.Y + r * cellH);
                Vector2 cMax = new(cMin.X + cellW, cMin.Y + cellH);

                if (idx >= activeFrames)
                {
                    draw.AddRectFilled(cMin, cMax, unusedFill);
                    draw.AddLine(cMin + new Vector2(2f, 2f), cMax - new Vector2(2f, 2f), unusedLine, 1f);
                }
                else if (textureId.Handle == 0 && totalCells <= 64)
                {
                    Vector2 center = (cMin + cMax) * 0.5f;
                    float rad = MathF.Min(cellW, cellH) * 0.24f;
                    float tNorm = activeFrames > 1 ? (float)idx / (activeFrames - 1) : 0.5f;
                    byte alpha = (byte)Math.Clamp(70 + (int)(130f * (1f - MathF.Abs(tNorm * 2f - 1f))), 50, 210);
                    draw.AddCircleFilled(center, MathF.Max(2f, rad), PackRgba(110, 195, 255, alpha), 12);
                }

                if (showCellNumbers)
                {
                    string numText = idx.ToString();
                    Vector2 txtPos = new(MathF.Round(cMin.X + 3f), MathF.Round(cMin.Y + 2f));
                    uint txtCol = idx < activeFrames ? PackRgba(240, 245, 255, 225) : PackRgba(130, 136, 148, 180);
                    draw.AddText(txtPos + new Vector2(1f, 1f), PackRgba(0, 0, 0, 200), numText);
                    draw.AddText(txtPos, txtCol, numText);
                }
            }
        }

        // Crisp grid lines
        for (int c = 1; c < cols; c++)
        {
            float gx = MathF.Round(boxMin.X + c * cellW);
            draw.AddLine(new Vector2(gx, boxMin.Y), new Vector2(gx, boxMax.Y), gridLineCol, 1f);
        }

        for (int r = 1; r < rowCount; r++)
        {
            float gy = MathF.Round(boxMin.Y + r * cellH);
            draw.AddLine(new Vector2(boxMin.X, gy), new Vector2(boxMax.X, gy), gridLineCol, 1f);
        }

        // Highlight active frame
        if (highlightFrame >= 0 && highlightFrame < totalCells)
        {
            int hc = highlightFrame % cols;
            int hr = highlightFrame / cols;
            Vector2 hMin = new(boxMin.X + hc * cellW + 1f, boxMin.Y + hr * cellH + 1f);
            Vector2 hMax = new(boxMin.X + (hc + 1) * cellW - 1f, boxMin.Y + (hr + 1) * cellH - 1f);
            draw.AddRectFilled(hMin, hMax, activeHlFill);
            draw.AddRect(hMin, hMax, activeHlBorder, 1f, ImDrawFlags.None, 2.0f);
        }

        // Highlight hovered frame + tooltip
        if (hoveredFrame >= 0 && hoveredFrame < totalCells)
        {
            int hc = hoveredFrame % cols;
            int hr = hoveredFrame / cols;
            Vector2 hMin = new(boxMin.X + hc * cellW + 1f, boxMin.Y + hr * cellH + 1f);
            Vector2 hMax = new(boxMin.X + (hc + 1) * cellW - 1f, boxMin.Y + (hr + 1) * cellH - 1f);
            draw.AddRect(hMin, hMax, hoverHlBorder, 1f, ImDrawFlags.None, 2.0f);

            ImGui.BeginTooltip();
            string status = hoveredFrame < activeFrames ? "Active" : "Unused";
            ImGui.TextUnformatted($"Frame {hoveredFrame} (col {hc}, row {hr}) · {status} ({activeFrames}/{totalCells})");
            ImGui.EndTooltip();
        }

        draw.AddRect(boxMin, boxMax, PackRgba(82, 90, 108, 240), 2f, ImDrawFlags.None, 1f);
        ImGui.PopID();
        return hoveredFrame;
    }

    private static Vector2 CurveToScreen(float t, float v, float minVal, float valSpan, Vector2 plotMin, float plotW, float plotH)
    {
        float safeSpan = float.IsFinite(valSpan) && valSpan > 1e-6f ? valSpan : 1f;
        float safeMin = SanitizeFinite(minVal);
        float nx = ClampFinite(t, 0f, 1f, 0f);
        float ny = ClampFinite((SanitizeFinite(v, safeMin) - safeMin) / safeSpan, 0f, 1f, 0f);
        float x = SanitizeFinite(plotMin.X) + nx * MathF.Max(0f, SanitizeFinite(plotW));
        float y = SanitizeFinite(plotMin.Y) + (1f - ny) * MathF.Max(0f, SanitizeFinite(plotH));
        return new Vector2(x, y);
    }

    private static void DrawDiamond(ImDrawListPtr draw, Vector2 center, float radius, uint fillCol, uint borderCol, float thickness)
    {
        Vector2 top = new(center.X, center.Y - radius);
        Vector2 right = new(center.X + radius, center.Y);
        Vector2 bottom = new(center.X, center.Y + radius);
        Vector2 left = new(center.X - radius, center.Y);

        draw.AddQuadFilled(top, right, bottom, left, fillCol);
        draw.AddQuad(top, right, bottom, left, borderCol, thickness);
    }

    private static void DrawCheckerboard(ImDrawListPtr draw, Vector2 min, Vector2 max, float cellSize)
    {
        uint light = PackRgba(62, 66, 76, 255);
        uint dark = PackRgba(40, 44, 52, 255);
        draw.AddRectFilled(min, max, dark);
        draw.PushClipRect(min, max, true);

        int cols = (int)MathF.Ceiling((max.X - min.X) / cellSize);
        int rows = (int)MathF.Ceiling((max.Y - min.Y) / cellSize);
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (((r + c) & 1) == 0)
                {
                    Vector2 cMin = new(min.X + c * cellSize, min.Y + r * cellSize);
                    Vector2 cMax = new(MathF.Min(max.X, cMin.X + cellSize), MathF.Min(max.Y, cMin.Y + cellSize));
                    draw.AddRectFilled(cMin, cMax, light);
                }
            }
        }

        draw.PopClipRect();
    }

    private static float FindBestInsertTime(in FloatCurve8 curve, int count)
    {
        if (count <= 0)
        {
            return 0.5f;
        }

        if (count == 1)
        {
            float t0 = curve.GetKey(0).Time;
            return t0 < 0.5f ? 1f : 0f;
        }

        float bestGap = -1f;
        float bestT = 0.5f;
        for (int i = 0; i < count - 1; i++)
        {
            float a = curve.GetKey(i).Time;
            float b = curve.GetKey(i + 1).Time;
            float gap = b - a;
            if (gap > bestGap)
            {
                bestGap = gap;
                bestT = (a + b) * 0.5f;
            }
        }

        return Math.Clamp(bestT, 0f, 1f);
    }

    private static float FindBestInsertStopTime(in ColorGradient8 gradient, int count)
    {
        float bestGap = -1f;
        float bestT = 0.5f;
        for (int i = 0; i < count - 1; i++)
        {
            float a = gradient.GetStop(i).Time;
            float b = gradient.GetStop(i + 1).Time;
            float gap = b - a;
            if (gap > bestGap)
            {
                bestGap = gap;
                bestT = (a + b) * 0.5f;
            }
        }

        return Math.Clamp(bestT, 0f, 1f);
    }

    private static bool TryAddCurveKeyTracked(ref FloatCurve8 curve, float time, float value, out int insertedIndex)
    {
        int count = Math.Clamp(curve.Count, 0, FloatCurve8.MaxKeys);
        if (count >= FloatCurve8.MaxKeys)
        {
            insertedIndex = count - 1;
            return false;
        }

        curve.SetKey(count, time, value);
        insertedIndex = ReorderCurveKeyTracked(ref curve, count);
        return true;
    }

    private static int ReorderCurveKeyTracked(ref FloatCurve8 curve, int index)
    {
        int count = Math.Clamp(curve.Count, 0, FloatCurve8.MaxKeys);
        int cur = Math.Clamp(index, 0, Math.Max(0, count - 1));
        while (cur > 0 && curve.Keys[cur].Time < curve.Keys[cur - 1].Time)
        {
            FloatCurveKey tmp = curve.Keys[cur - 1];
            curve.Keys[cur - 1] = curve.Keys[cur];
            curve.Keys[cur] = tmp;
            cur--;
        }

        while (cur < count - 1 && curve.Keys[cur].Time > curve.Keys[cur + 1].Time)
        {
            FloatCurveKey tmp = curve.Keys[cur + 1];
            curve.Keys[cur + 1] = curve.Keys[cur];
            curve.Keys[cur] = tmp;
            cur++;
        }

        return cur;
    }

    private static bool TryAddGradientStopTracked(ref ColorGradient8 gradient, float time, Vec4 color, out int insertedIndex)
    {
        int count = Math.Clamp(gradient.Count, 0, ColorGradient8.MaxStops);
        if (count >= ColorGradient8.MaxStops)
        {
            insertedIndex = count - 1;
            return false;
        }

        gradient.SetStop(count, time, color);
        insertedIndex = ReorderGradientStopTracked(ref gradient, count);
        return true;
    }

    private static int ReorderGradientStopTracked(ref ColorGradient8 gradient, int index)
    {
        int count = Math.Clamp(gradient.Count, 0, ColorGradient8.MaxStops);
        int cur = Math.Clamp(index, 0, Math.Max(0, count - 1));
        while (cur > 0 && gradient.Stops[cur].Time < gradient.Stops[cur - 1].Time)
        {
            ColorGradientStop tmp = gradient.Stops[cur - 1];
            gradient.Stops[cur - 1] = gradient.Stops[cur];
            gradient.Stops[cur] = tmp;
            cur--;
        }

        while (cur < count - 1 && gradient.Stops[cur].Time > gradient.Stops[cur + 1].Time)
        {
            ColorGradientStop tmp = gradient.Stops[cur + 1];
            gradient.Stops[cur + 1] = gradient.Stops[cur];
            gradient.Stops[cur] = tmp;
            cur++;
        }

        return cur;
    }

    private static void RemoveBurstAt(ref VfxPresetData preset, int index)
    {
        int count = Math.Clamp(preset.BurstCount, 0, ParticleBurstEvent.MaxBursts);
        if (index < 0 || index >= count)
        {
            return;
        }

        for (int i = index; i < count - 1; i++)
        {
            preset.Bursts[i] = preset.Bursts[i + 1];
        }

        preset.Bursts[count - 1] = default;
        preset.BurstCount = count - 1;
    }

    private static float ChooseTickStep(float duration)
    {
        if (duration <= 1.2f)
        {
            return 0.25f;
        }

        if (duration <= 3.5f)
        {
            return 0.5f;
        }

        if (duration <= 8.0f)
        {
            return 1.0f;
        }

        if (duration <= 20.0f)
        {
            return 2.0f;
        }

        return 5.0f;
    }

    private static Vector4 GetAccentColor(float alpha)
    {
        Vector4 active = ImGui.GetStyle().Colors[(int)ImGuiCol.SliderGrabActive];
        if (active.X + active.Y + active.Z < 0.2f)
        {
            return new Vector4(0.28f, 0.62f, 0.96f, alpha);
        }

        return new Vector4(active.X, active.Y, active.Z, alpha);
    }

    private static uint PackHdrClampedRgba(Vec4 color)
    {
        byte r = (byte)Math.Clamp((int)MathF.Round(ClampFinite(color.X, 0f, 1f, 0f) * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(ClampFinite(color.Y, 0f, 1f, 0f) * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(ClampFinite(color.Z, 0f, 1f, 0f) * 255f), 0, 255);
        byte a = (byte)Math.Clamp((int)MathF.Round(ClampFinite(color.W, 0f, 1f, 0f) * 255f), 0, 255);
        return PackRgba(r, g, b, a);
    }

    private static uint PackRgba(byte r, byte g, byte b, byte a = 255)
    {
        return (uint)r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);
    }
}
