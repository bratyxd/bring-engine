import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

import {
  BUILTIN_UI_SHADERS,
  compileDomToBring,
  computeAnchorAndOffset,
  computeNineSliceBorders,
  mergePackManifest,
  normalizePackRelPath,
  parseCssBoxShadows,
  parseCssColor,
  parseCssLinearGradient,
  planBakeTargets,
  validateUiJson,
} from '../dom-to-bring.mjs';
import { extractDomSnapshot, getMcpEvaluateScript } from '../extract-dom.js';
import { parseCliArgs, readPngDimensions, runImport } from '../bring-ui-import.mjs';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const EXAMPLES_DIR = path.resolve(__dirname, '..', 'examples');

function makeNode(overrides = {}) {
  return {
    extractIndex: overrides.extractIndex ?? 0,
    tag: overrides.tag ?? 'div',
    id: overrides.id ?? '',
    className: overrides.className ?? '',
    role: overrides.role ?? '',
    inputType: overrides.inputType ?? '',
    disabled: overrides.disabled ?? false,
    checked: overrides.checked ?? null,
    value: overrides.value ?? null,
    textValue: overrides.textValue ?? null,
    min: overrides.min ?? null,
    max: overrides.max ?? null,
    text: overrides.text ?? '',
    hasElementChildren: Array.isArray(overrides.children) && overrides.children.length > 0,
    isSvg: overrides.isSvg ?? false,
    isImg: overrides.isImg ?? false,
    rect: overrides.rect ?? { x: 0, y: 0, width: 100, height: 40 },
    data: overrides.data ?? {},
    authored: overrides.authored ?? {},
    computed: {
      display: 'block',
      flexDirection: 'row',
      flexWrap: 'nowrap',
      gap: '0px',
      rowGap: '0px',
      columnGap: '0px',
      paddingTop: '0px',
      paddingRight: '0px',
      paddingBottom: '0px',
      paddingLeft: '0px',
      alignItems: 'normal',
      justifyContent: 'normal',
      position: 'static',
      flexGrow: '0',
      overflow: 'visible',
      overflowX: 'visible',
      overflowY: 'visible',
      backgroundColor: 'rgba(0, 0, 0, 0)',
      backgroundImage: 'none',
      borderTopLeftRadius: '0px',
      borderTopRightRadius: '0px',
      borderBottomRightRadius: '0px',
      borderBottomLeftRadius: '0px',
      borderTopWidth: '0px',
      borderRightWidth: '0px',
      borderBottomWidth: '0px',
      borderLeftWidth: '0px',
      borderTopStyle: 'none',
      borderRightStyle: 'none',
      borderBottomStyle: 'none',
      borderLeftStyle: 'none',
      boxShadow: 'none',
      color: 'rgb(255, 255, 255)',
      fontSize: '24px',
      lineHeight: 'normal',
      textAlign: 'left',
      whiteSpace: 'normal',
      opacity: '1',
      visibility: 'visible',
      pointerEvents: 'auto',
      backdropFilter: 'none',
      transform: 'none',
      clipPath: 'none',
      ...(overrides.computed || {}),
    },
    innerAccentColor: overrides.innerAccentColor ?? null,
    needsBakeHint: overrides.needsBakeHint ?? false,
    children: overrides.children ?? [],
  };
}

// Exact mirror of Bring Engine `UiSystem.ResolveAnchoredPos` (Y-up coordinates)
function bringResolveAnchoredPos(parent, anchor, offset, w, h) {
  let x;
  if (anchor === 'TopCenter' || anchor === 'Center' || anchor === 'BottomCenter') {
    x = parent.x + (parent.width - w) * 0.5;
  } else if (anchor === 'TopRight' || anchor === 'MiddleRight' || anchor === 'BottomRight') {
    x = parent.x + parent.width - w;
  } else {
    x = parent.x;
  }

  let y;
  if (anchor === 'TopLeft' || anchor === 'TopCenter' || anchor === 'TopRight') {
    y = parent.y + parent.height - h;
  } else if (anchor === 'MiddleLeft' || anchor === 'Center' || anchor === 'MiddleRight') {
    y = parent.y + (parent.height - h) * 0.5;
  } else {
    y = parent.y;
  }

  return { x: x + offset[0], y: y + offset[1] };
}

test('Flexbox mapping: Row, Column, Overlay, Grid, ScrollArea, sizing, padding, gaps, alignment', () => {
  const root = makeNode({
    extractIndex: 0,
    rect: { x: 0, y: 0, width: 1280, height: 720 },
    data: { id: 'root', name: 'Flex Test', scaleMode: 'MatchWidthOrHeight', scaleMatch: '0.5' },
    computed: {
      display: 'flex',
      flexDirection: 'column',
      paddingTop: '20px',
      paddingRight: '24px',
      paddingBottom: '16px',
      paddingLeft: '24px',
      rowGap: '12px',
      alignItems: 'center',
      justifyContent: 'space-between',
    },
    children: [
      makeNode({
        extractIndex: 1,
        rect: { x: 24, y: 20, width: 1232, height: 60 },
        data: { id: 'header_row' },
        authored: { width: '100%', height: '60px' },
        computed: {
          display: 'flex',
          flexDirection: 'row',
          columnGap: '16px',
          rowGap: '4px',
          alignItems: 'flex-end',
          justifyContent: 'center',
        },
        children: [
          makeNode({
            extractIndex: 2,
            tag: 'span',
            text: 'Logo',
            rect: { x: 24, y: 20, width: 100, height: 30 },
            data: { id: 'logo_lbl' },
            computed: { fontSize: '24px', lineHeight: '30px' },
          }),
          makeNode({
            extractIndex: 3,
            rect: { x: 140, y: 20, width: 600, height: 60 },
            data: { id: 'spacer' },
            computed: { flexGrow: '2' },
          }),
          makeNode({
            extractIndex: 4,
            rect: { x: 756, y: 20, width: 308, height: 60 },
            data: { id: 'right_slot' },
            authored: { width: '25%', height: '60px' },
          }),
        ],
      }),
      makeNode({
        extractIndex: 5,
        rect: { x: 24, y: 92, width: 800, height: 220 },
        data: { id: 'card_grid' },
        authored: { width: '800px', height: '220px' },
        computed: {
          display: 'flex',
          flexDirection: 'row',
          flexWrap: 'wrap',
          columnGap: '14px',
          rowGap: '22px',
        },
        children: [
          makeNode({
            extractIndex: 6,
            rect: { x: 24, y: 92, width: 180, height: 90 },
            data: { id: 'grid_item_1' },
            authored: { width: '180px', height: '90px' },
            computed: { backgroundColor: 'rgb(30, 41, 59)' },
          }),
        ],
      }),
      makeNode({
        extractIndex: 7,
        rect: { x: 24, y: 324, width: 400, height: 180 },
        data: { id: 'overlay_box' },
        authored: { width: '400px', height: '180px' },
        computed: { display: 'block', position: 'relative' },
        children: [
          makeNode({
            extractIndex: 8,
            rect: { x: 34, y: 334, width: 80, height: 30 },
            data: { id: 'overlay_child' },
            authored: { left: '10px', top: '10px', width: '80px', height: '30px' },
            computed: { position: 'absolute' },
          }),
        ],
      }),
      makeNode({
        extractIndex: 9,
        rect: { x: 24, y: 516, width: 400, height: 160 },
        data: { id: 'log_scroll' },
        authored: { width: '400px', height: '160px' },
        computed: {
          display: 'flex',
          flexDirection: 'column',
          overflowY: 'auto',
          rowGap: '8px',
        },
        children: [
          makeNode({
            extractIndex: 10,
            tag: 'p',
            text: 'Line 1',
            rect: { x: 24, y: 516, width: 380, height: 24 },
            data: { id: 'line_1' },
          }),
        ],
      }),
    ],
  });

  const { uiJson, errors } = compileDomToBring(
    { schemaVersion: 1, name: 'Flex Test', viewport: { width: 1280, height: 720 }, root },
    { fontBasePx: 48 }
  );

  assert.deepEqual(errors, []);
  assert.equal(uiJson.scaleMode, 'MatchWidthOrHeight');
  assert.equal(uiJson.scaleMatch, 0.5);

  const byId = Object.fromEntries(uiJson.nodes.map((n) => [n.id, n]));
  assert.equal(byId.root.style.direction, 'Column');
  assert.deepEqual(byId.root.style.padding, { left: 24, bottom: 16, right: 24, top: 20 });
  assert.equal(byId.root.style.gap, 12);
  assert.equal(byId.root.style.alignItems, 'Center');
  assert.equal(byId.root.style.justifyContent, 'SpaceBetween');

  assert.equal(byId.header_row.style.direction, 'Row');
  assert.equal(byId.header_row.style.gap, 16); // columnGap on Row!
  assert.equal(byId.header_row.style.alignItems, 'End');
  assert.equal(byId.header_row.style.justifyContent, 'Center');
  assert.deepEqual(byId.header_row.style.width, { mode: 'Percent', value: 1 });
  assert.deepEqual(byId.header_row.style.height, { mode: 'Fixed', value: 60 });

  assert.equal(byId.logo_lbl.kind, 'Label');
  assert.deepEqual(byId.logo_lbl.style.width, { mode: 'Fit', value: 0 });
  assert.equal(byId.logo_lbl.style.fontScale, 0.5); // 24 / 48
  assert.equal(byId.logo_lbl.style.lineSpacing, 1.25); // 30 / 24

  assert.deepEqual(byId.spacer.style.width, { mode: 'Grow', value: 2 });
  assert.deepEqual(byId.right_slot.style.width, { mode: 'Percent', value: 0.25 });

  assert.equal(byId.card_grid.style.direction, 'Grid');
  assert.equal(byId.card_grid.style.gap, 14);
  assert.equal(byId.card_grid.style.crossGap, 22);

  assert.equal(byId.overlay_box.style.direction, 'Overlay');
  assert.equal(byId.overlay_child.style.anchor, 'TopLeft');
  assert.deepEqual(byId.overlay_child.style.anchorOffset, [10, -10]);

  assert.equal(byId.log_scroll.kind, 'ScrollArea');
  assert.equal(byId.log_scroll.style.clipChildren, true);
  assert.equal(byId.log_scroll.style.blockPointer, true);
});

test('Exact Y-down CSS -> Bring Engine Y-up UiAnchor + AnchorOffset across ALL 9 anchor points', () => {
  const parentInner = { x: 100, y: 50, width: 1000, height: 600 };
  const w = 200;
  const h = 80;

  const cases = [
    // Exact pinned positions + non-zero offsets across every single anchor!
    { anchor: 'TopLeft', child: { x: 116, y: 66, width: w, height: h }, expectedOffset: [16, -16] },
    { anchor: 'TopCenter', child: { x: 512, y: 74, width: w, height: h }, expectedOffset: [12, -24] },
    { anchor: 'TopRight', child: { x: 870, y: 68, width: w, height: h }, expectedOffset: [-30, -18] },
    { anchor: 'MiddleLeft', child: { x: 140, y: 300, width: w, height: h }, expectedOffset: [40, 10] },
    { anchor: 'Center', child: { x: 500, y: 310, width: w, height: h }, expectedOffset: [0, 0] },
    { anchor: 'MiddleRight', child: { x: 855, y: 325, width: w, height: h }, expectedOffset: [-45, -15] },
    { anchor: 'BottomLeft', child: { x: 114, y: 560, width: w, height: h }, expectedOffset: [14, 10] },
    { anchor: 'BottomCenter', child: { x: 490, y: 542, width: w, height: h }, expectedOffset: [-10, 28] },
    { anchor: 'BottomRight', child: { x: 876, y: 546, width: w, height: h }, expectedOffset: [-24, 24] },
  ];

  // Bring Engine parent inner rect in Y-up local coords (0, 0, PW, PH)
  const bringParent = { x: 0, y: 0, width: parentInner.width, height: parentInner.height };

  for (const tc of cases) {
    const res = computeAnchorAndOffset(tc.child, parentInner, tc.anchor);
    assert.equal(res.anchor, tc.anchor, `Anchor mismatch for ${tc.anchor}`);
    assert.deepEqual(res.anchorOffset, tc.expectedOffset, `Offset mismatch for ${tc.anchor}`);

    // Verify exact algebraic round-trip through Bring Engine's ResolveAnchoredPos
    const resolved = bringResolveAnchoredPos(bringParent, res.anchor, res.anchorOffset, w, h);
    const expectedBringX = tc.child.x - parentInner.x;
    const expectedBringY = parentInner.height - (tc.child.y - parentInner.y) - h;
    assert.ok(
      Math.abs(resolved.x - expectedBringX) < 1e-4 && Math.abs(resolved.y - expectedBringY) < 1e-4,
      `Round-trip mismatch for ${tc.anchor}: got (${resolved.x}, ${resolved.y}), expected (${expectedBringX}, ${expectedBringY})`
    );
  }

  // Auto-inferred anchors without explicit data-ui-anchor
  const autoCenter = computeAnchorAndOffset({ x: 500, y: 310, width: w, height: h }, parentInner, null, {
    left: '50%',
    top: '50%',
    transform: 'translate(-50%, -50%)',
  });
  assert.equal(autoCenter.anchor, 'Center');
  assert.deepEqual(autoCenter.anchorOffset, [0, 0]);

  const autoBottomRight = computeAnchorAndOffset({ x: 880, y: 550, width: w, height: h }, parentInner, null, {
    right: '20px',
    bottom: '20px',
  });
  assert.equal(autoBottomRight.anchor, 'BottomRight');
  assert.deepEqual(autoBottomRight.anchorOffset, [-20, 20]);
});

test('Auto 9-slice border calculation at 1x & 2x bakeScale, sliceScale = 1/bakeScale, clamping & zero-slice icons', () => {
  const card = makeNode({
    rect: { x: 0, y: 0, width: 400, height: 240 },
    computed: {
      backgroundColor: 'rgb(15, 23, 42)',
      borderTopLeftRadius: '14px',
      borderTopRightRadius: '14px',
      borderBottomRightRadius: '14px',
      borderBottomLeftRadius: '14px',
      borderTopWidth: '2px',
      borderRightWidth: '2px',
      borderBottomWidth: '2px',
      borderLeftWidth: '2px',
      borderTopStyle: 'solid',
      borderRightStyle: 'solid',
      borderBottomStyle: 'solid',
      borderLeftStyle: 'solid',
      boxShadow: '0px 8px 20px 4px rgba(0, 0, 0, 0.5)',
    },
  });

  // 14 + 2 + 4 = 20 CSS px -> [20, 20, 20, 20] at 1x, [40, 40, 40, 40] at 2x
  assert.deepEqual(computeNineSliceBorders(card, { bakeScale: 1 }), [20, 20, 20, 20]);
  assert.deepEqual(computeNineSliceBorders(card, { bakeScale: 2 }), [40, 40, 40, 40]);

  // Asymmetric radii + inset shadow order [Left, Bottom, Right, Top]
  const asym = makeNode({
    rect: { x: 0, y: 0, width: 300, height: 120 },
    computed: {
      backgroundColor: 'rgb(20, 30, 50)',
      borderTopLeftRadius: '16px',
      borderTopRightRadius: '6px',
      borderBottomRightRadius: '8px',
      borderBottomLeftRadius: '10px',
      borderLeftWidth: '2px',
      borderLeftStyle: 'solid',
      boxShadow: 'inset 0px 4px 6px 2px rgba(255, 255, 255, 0.2)',
    },
  });
  // Left: rad=max(16,10)=16, bw=2, inset=0+3+2=5 => 23 -> 46 at 2x
  // Bottom: rad=max(10,8)=10, bw=0, inset=0+3+2=5 => 15 -> 30 at 2x
  // Right: rad=max(6,8)=8, bw=0, inset=0+3+2=5 => 13 -> 26 at 2x
  // Top: rad=max(16,6)=16, bw=0, inset=4+3+2=9 => 25 -> 50 at 2x
  assert.deepEqual(computeNineSliceBorders(asym, { bakeScale: 2 }), [46, 30, 26, 50]);

  // Clamping guard on tiny pill button where borders exceed pixel height/width
  const tinyPill = makeNode({
    rect: { x: 0, y: 0, width: 40, height: 20 },
    computed: {
      backgroundColor: 'rgb(56, 189, 248)',
      borderTopLeftRadius: '20px',
      borderTopRightRadius: '20px',
      borderBottomRightRadius: '20px',
      borderBottomLeftRadius: '20px',
      borderTopWidth: '4px',
      borderRightWidth: '4px',
      borderBottomWidth: '4px',
      borderLeftWidth: '4px',
      borderTopStyle: 'solid',
      borderRightStyle: 'solid',
      borderBottomStyle: 'solid',
      borderLeftStyle: 'solid',
    },
  });
  const clamped = computeNineSliceBorders(tinyPill, { bakeScale: 2, pixelWidth: 80, pixelHeight: 40 });
  assert.ok(clamped[0] + clamped[2] < 80, `Expected L+R < 80, got ${clamped}`);
  assert.ok(clamped[1] + clamped[3] < 40, `Expected B+T < 40, got ${clamped}`);
  assert.ok(clamped.every((v) => Number.isInteger(v) && v >= 0));

  // Explicit data-ui-slice="L,B,R,T" scaled by bakeScale
  const explicit = makeNode({
    rect: { x: 0, y: 0, width: 200, height: 100 },
    data: { slice: '12,6,12,8' },
  });
  assert.deepEqual(computeNineSliceBorders(explicit, { bakeScale: 2 }), [24, 12, 24, 16]);

  // Icons / SVGs MUST produce zero borders
  const svgIcon = makeNode({
    tag: 'svg',
    isSvg: true,
    rect: { x: 0, y: 0, width: 64, height: 64 },
    computed: { borderTopLeftRadius: '12px', borderTopWidth: '2px', borderTopStyle: 'solid' },
  });
  assert.deepEqual(computeNineSliceBorders(svgIcon, { bakeScale: 2 }), [0, 0, 0, 0]);

  // Verify compiled sliceScale === 1 / bakeScale (0.5 at 2x, 1 at 1x)
  const snap2x = compileDomToBring(
    { schemaVersion: 1, name: 'Slice Test', viewport: { width: 400, height: 240 }, root: card },
    { bakeScale: 2 }
  );
  assert.equal(snap2x.uiJson.nodes[0].style.sliceScale, 0.5);
  assert.deepEqual(snap2x.packSprites[0].slice, [40, 40, 40, 40]);

  const snap1x = compileDomToBring(
    { schemaVersion: 1, name: 'Slice Test', viewport: { width: 400, height: 240 }, root: card },
    { bakeScale: 1 }
  );
  assert.equal(snap1x.uiJson.nodes[0].style.sliceScale, 1);
  assert.deepEqual(snap1x.packSprites[0].slice, [20, 20, 20, 20]);
});

test('Shader-mode auto-mapping (ui_rounded_panel, ui_gradient) & explicit data-ui-shader / blend / textShader', () => {
  const root = makeNode({
    extractIndex: 0,
    rect: { x: 0, y: 0, width: 1280, height: 720 },
    data: { id: 'shader_root' },
    computed: { display: 'flex', flexDirection: 'column', rowGap: '12px' },
    children: [
      makeNode({
        extractIndex: 1,
        rect: { x: 0, y: 0, width: 320, height: 80 },
        data: { id: 'auto_rounded' },
        authored: { width: '320px', height: '80px' },
        computed: {
          backgroundColor: 'rgb(20, 30, 50)',
          borderTopLeftRadius: '12px',
          borderTopRightRadius: '12px',
          borderBottomRightRadius: '12px',
          borderBottomLeftRadius: '12px',
          borderTopWidth: '2px',
          borderRightWidth: '2px',
          borderBottomWidth: '2px',
          borderLeftWidth: '2px',
          borderTopColor: 'rgb(180, 220, 255)',
          borderTopStyle: 'solid',
          borderRightStyle: 'solid',
          borderBottomStyle: 'solid',
          borderLeftStyle: 'solid',
        },
      }),
      makeNode({
        extractIndex: 2,
        rect: { x: 0, y: 92, width: 320, height: 80 },
        data: { id: 'auto_gradient' },
        authored: { width: '320px', height: '80px' },
        computed: {
          backgroundImage: 'linear-gradient(90deg, rgb(200, 200, 200) 0%, rgb(100, 100, 100) 100%)',
          borderTopLeftRadius: '10px',
          borderTopRightRadius: '10px',
          borderBottomRightRadius: '10px',
          borderBottomLeftRadius: '10px',
        },
      }),
      makeNode({
        extractIndex: 3,
        tag: 'button',
        text: 'FOIL CTA',
        rect: { x: 0, y: 184, width: 240, height: 52 },
        data: {
          id: 'explicit_sheen_btn',
          shader: 'builtin/ui_sheen',
          textShader: 'assets/shaders/gold_text.hlsl',
          shaderParams: '0.8, 0.2, 0.55, 0.25',
          blend: 'Additive',
        },
        authored: { width: '240px', height: '52px' },
        computed: {
          backgroundImage: 'linear-gradient(180deg, #0ea5e9, #0369a1)',
          borderTopLeftRadius: '12px',
          borderTopRightRadius: '12px',
          borderBottomRightRadius: '12px',
          borderBottomLeftRadius: '12px',
        },
      }),
      makeNode({
        extractIndex: 4,
        rect: { x: 0, y: 248, width: 320, height: 80 },
        data: { id: 'shadowed_fallback' },
        authored: { width: '320px', height: '80px' },
        computed: {
          backgroundColor: 'rgb(15, 23, 42)',
          borderTopLeftRadius: '12px',
          borderTopRightRadius: '12px',
          borderBottomRightRadius: '12px',
          borderBottomLeftRadius: '12px',
          boxShadow: '0px 10px 24px 0px rgba(0, 0, 0, 0.6)',
        },
      }),
    ],
  });

  const { uiJson, errors } = compileDomToBring(
    { schemaVersion: 1, name: 'Shader Test', viewport: { width: 1280, height: 720 }, root },
    { renderMode: 'shader', bakeScale: 2 }
  );

  assert.deepEqual(errors, []);
  const byId = Object.fromEntries(uiJson.nodes.map((n) => [n.id, n]));

  // Auto rounded panel -> builtin/ui_rounded_panel, no atlasRegion
  assert.equal(byId.auto_rounded.shader, BUILTIN_UI_SHADERS.RoundedPanel);
  assert.equal(byId.auto_rounded.atlasRegion, '');
  assert.equal(byId.auto_rounded.style.shaderParams[0], 12);
  assert.equal(byId.auto_rounded.style.shaderParams[1], 2);
  assert.ok(byId.auto_rounded.style.shaderParams[2] > 0); // brighter border -> positive rim boost
  assert.equal(byId.auto_rounded.style.blendMode, 'AlphaBlend');

  // Auto gradient -> builtin/ui_gradient, 90deg CSS (left-to-right) => +90deg (+PI/2) matching ui_gradient.hlsl dir=(sin,cos)
  assert.equal(byId.auto_gradient.shader, BUILTIN_UI_SHADERS.Gradient);
  assert.equal(byId.auto_gradient.atlasRegion, '');
  assert.ok(Math.abs(byId.auto_gradient.style.shaderParams[0] - Math.PI / 2) < 1e-3);
  assert.equal(byId.auto_gradient.style.shaderParams[1], 10);
  assert.ok(Math.abs(byId.auto_gradient.style.shaderParams[2] - 0.5) < 1e-2);

  // Explicit sheen overlay on styled button -> STILL bakes chrome + attaches shader, params, blendMode, textShader!
  assert.equal(byId.explicit_sheen_btn.shader, BUILTIN_UI_SHADERS.Sheen);
  assert.equal(byId.explicit_sheen_btn.textShader, 'assets/shaders/gold_text.hlsl');
  assert.deepEqual(byId.explicit_sheen_btn.style.shaderParams, [0.8, 0.2, 0.55, 0.25]);
  assert.equal(byId.explicit_sheen_btn.style.blendMode, 'Additive');
  assert.ok(byId.explicit_sheen_btn.atlasRegion.startsWith('ui/explicit_sheen_btn_'));

  // Shadowed panel falls back to baking even in renderMode='shader'
  assert.equal(byId.shadowed_fallback.shader, undefined);
  assert.ok(byId.shadowed_fallback.atlasRegion.startsWith('ui/shadowed_fallback_'));
});

test('pack.json non-destructive merge, deduplication, path normalization & traversal guard', () => {
  const existing = {
    compression: 'lz4',
    atlas_compression: 'auto',
    gltf_texture_compression: 'auto',
    max_atlas_size: 1024,
    atlas_padding: 2,
    custom_tool_tag: 'keep-me',
    sprites: [
      { path: 'textures/arena_grid.png', name: 'textures/arena_grid', atlas: false, wrap: true },
      { path: 'ui/btn_old.png', name: 'ui/btn_old', slice: [8, 8, 8, 8], pivot: [0.25, 0.75] },
    ],
    fonts: [
      { path: 'fonts/inter.ttf', name: 'fonts/inter', pixel_size: 48, atlas_size: 1024, sdf_padding: 8 },
    ],
  };

  const generated = [
    { path: '.\\ui\\btn_old.png', name: 'ui/btn_old', slice: [24, 24, 24, 24] },
    { path: './ui/card_abc12345.png', name: 'ui/card_abc12345', slice: [32, 32, 32, 32] },
    { path: 'ui/card_abc12345.png', name: 'ui/card_abc12345', slice: [32, 32, 32, 32] }, // duplicate!
    { path: 'ui/emblem_99999999.png', name: 'ui/emblem_99999999', slice: [0, 0, 0, 0] }, // icon: no slice!
  ];

  const merged = mergePackManifest(existing, generated);

  // Preserved top-level metadata & fonts & hand-authored sprites
  assert.equal(merged.compression, 'lz4');
  assert.equal(merged.max_atlas_size, 1024);
  assert.equal(merged.custom_tool_tag, 'keep-me');
  assert.equal(merged.fonts.length, 1);
  assert.equal(merged.sprites.length, 4);

  const arenaGrid = merged.sprites.find((s) => s.name === 'textures/arena_grid');
  assert.equal(arenaGrid.atlas, false);
  assert.equal(arenaGrid.wrap, true);

  // Updated in-place while preserving hand-authored pivot
  const btnOld = merged.sprites.find((s) => s.name === 'ui/btn_old');
  assert.equal(btnOld.path, 'ui/btn_old.png');
  assert.deepEqual(btnOld.slice, [24, 24, 24, 24]);
  assert.deepEqual(btnOld.pivot, [0.25, 0.75]);

  // Deduplicated new card
  const cards = merged.sprites.filter((s) => s.name === 'ui/card_abc12345');
  assert.equal(cards.length, 1);
  assert.equal(cards[0].path, 'ui/card_abc12345.png');

  // Icon omits slice field when all zeros
  const emblem = merged.sprites.find((s) => s.name === 'ui/emblem_99999999');
  assert.equal(emblem.slice, undefined);

  // Path normalization and traversal rejection
  assert.equal(normalizePackRelPath('./ui\\nested//panel.png'), 'ui/nested/panel.png');
  assert.throws(() => mergePackManifest(existing, [{ path: '../escape.png', name: 'escape' }]));
});

test('Color, gradient, box-shadow parsers, unsupported CSS warnings, and validation errors', () => {
  assert.deepEqual(parseCssColor('#fff'), [1, 1, 1, 1]);
  assert.deepEqual(parseCssColor('#0f08'), [0, 1, 0, 0.5333]);
  assert.deepEqual(parseCssColor('#38bdf8', 0.5), [0.2196, 0.7412, 0.9725, 0.5]);
  assert.deepEqual(parseCssColor('rgb(51 102 153 / 50%)'), [0.2, 0.4, 0.6, 0.5]);
  assert.deepEqual(parseCssColor('transparent'), [0, 0, 0, 0]);

  const grad = parseCssLinearGradient('linear-gradient(to bottom, #ffffff 0%, #000000 100%)');
  assert.equal(grad.angleDeg, 180);
  assert.equal(grad.bringAngleRad, 0);
  assert.equal(grad.stops.length, 2);

  const shadows = parseCssBoxShadows('0px 8px 16px 2px rgba(0,0,0,0.4), inset 0px 2px 4px 1px #ffffff');
  assert.equal(shadows.length, 2);
  assert.equal(shadows[0].inset, false);
  assert.equal(shadows[0].spread, 2);
  assert.equal(shadows[1].inset, true);
  assert.equal(shadows[1].offsetY, 2);

  // Unsupported CSS warnings (and NO false warning on pure translate centering!)
  const warnRoot = makeNode({
    extractIndex: 0,
    rect: { x: 0, y: 0, width: 800, height: 600 },
    data: { id: 'warn_root' },
    computed: {
      display: 'flex',
      flexDirection: 'row-reverse',
      justifyContent: 'space-evenly',
      backdropFilter: 'blur(12px)',
      clipPath: 'circle(50%)',
      transform: 'matrix(0.866, 0.5, -0.5, 0.866, 0, 0)',
    },
    children: [
      makeNode({
        extractIndex: 1,
        rect: { x: 300, y: 250, width: 200, height: 100 },
        data: { id: 'pure_translate_ok' },
        computed: { transform: 'matrix(1, 0, 0, 1, -100, -50)' },
      }),
    ],
  });
  const res = compileDomToBring({ schemaVersion: 1, name: 'Warn Test', viewport: { width: 800, height: 600 }, root: warnRoot });
  assert.ok(res.warnings.some((w) => w.includes('backdrop-filter')));
  assert.ok(res.warnings.some((w) => w.includes('clip-path')));
  assert.ok(res.warnings.some((w) => w.includes('transform')));
  assert.ok(res.warnings.some((w) => w.includes('flex-direction')));
  assert.ok(res.warnings.some((w) => w.includes('justify-content')));
  assert.ok(!res.warnings.some((w) => w.includes('pure_translate_ok')));

  // Validation catches invalid hierarchy / leaf parent / duplicate IDs
  const bad = structuredClone(res.uiJson);
  bad.nodes[1].id = bad.nodes[0].id;
  bad.nodes[0].kind = 'Button'; // leaf kind cannot have child!
  const check = validateUiJson(bad);
  assert.equal(check.valid, false);
  assert.ok(check.errors.some((e) => e.includes('Duplicate node id')));
  assert.ok(check.errors.some((e) => e.includes('leaf kind')));
});

test('End-to-end compilation of examples/main_menu.snapshot.json matches canonical examples/main_menu.ui.json', () => {
  const snapshotPath = path.join(EXAMPLES_DIR, 'main_menu.snapshot.json');
  const expectedPath = path.join(EXAMPLES_DIR, 'main_menu.ui.json');

  const snapshot = JSON.parse(fs.readFileSync(snapshotPath, 'utf8'));
  const expected = JSON.parse(fs.readFileSync(expectedPath, 'utf8'));

  const result = compileDomToBring(snapshot, { bakeScale: 2, fontBasePx: 48, renderMode: 'auto' });
  assert.deepEqual(result.errors, []);
  assert.deepEqual(result.uiJson, expected);

  // Verify key features inside canonical example:
  const byId = Object.fromEntries(result.uiJson.nodes.map((n) => [n.id, n]));
  assert.equal(result.uiJson.referenceWidth, 1920);
  assert.equal(result.uiJson.referenceHeight, 1080);
  assert.equal(result.uiJson.scaleMode, 'Expand');

  // 3 identical secondary buttons deduplicated to 1 shared baked atlas region!
  assert.equal(byId.btn_loadout.atlasRegion, byId.btn_settings.atlasRegion);
  assert.equal(byId.btn_loadout.atlasRegion, byId.btn_quit.atlasRegion);
  assert.equal(byId.btn_loadout.style.sliceScale, 0.5);

  // Sheen button & radial fill meter & gradient card & rounded status badge
  assert.equal(byId.btn_play.shader, BUILTIN_UI_SHADERS.Sheen);
  assert.equal(byId.ult_cooldown.shader, BUILTIN_UI_SHADERS.RadialFill);
  assert.equal(byId.ult_cooldown.style.blendMode, 'Additive');
  assert.equal(byId.settings_card.shader, BUILTIN_UI_SHADERS.Gradient);
  assert.equal(byId.status_badge.shader, BUILTIN_UI_SHADERS.RoundedPanel);

  // SVG icon uses Fixed CSS dimensions and zero 9-slice borders in packSprites
  assert.equal(byId.emblem_icon.kind, 'Image');
  assert.deepEqual(byId.emblem_icon.style.width, { mode: 'Fixed', value: 72 });
  assert.deepEqual(byId.emblem_icon.style.height, { mode: 'Fixed', value: 72 });
  const emblemPackEntry = result.packSprites.find((s) => s.name === byId.emblem_icon.atlasRegion);
  assert.ok(emblemPackEntry);
  assert.equal(emblemPackEntry.slice, undefined);

  // Plan bake targets matches baked node count
  const targets = planBakeTargets(snapshot, { renderMode: 'auto', bakeScale: 2 });
  assert.equal(targets.length, result.stats.bakedNodeCount);
});

test('CLI parseCliArgs, readPngDimensions, extract-dom.js self-containment & offline --project write', async () => {
  const parsed = parseCliArgs([
    '--dom-json',
    'snap.json',
    '--project',
    'my-game',
    '--bundle',
    'common',
    '--width',
    '1280',
    '--height',
    '720',
    '--bake-scale',
    '2',
    '--render-mode',
    'shader',
    '--font-base-px',
    '64',
    '--dry-run',
  ]);
  assert.equal(parsed.domJson, 'snap.json');
  assert.equal(parsed.bundle, 'common');
  assert.equal(parsed.width, 1280);
  assert.equal(parsed.height, 720);
  assert.equal(parsed.renderMode, 'shader');
  assert.equal(parsed.fontBasePx, 64);
  assert.equal(parsed.dryRun, true);

  assert.throws(() => parseCliArgs(['--render-mode', 'invalid']));
  assert.throws(() => parseCliArgs(['--unknown-flag']));

  // Valid PNG IHDR buffer test
  const fakePng = Buffer.alloc(24);
  Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]).copy(fakePng, 0);
  fakePng.writeUInt32BE(784, 16);
  fakePng.writeUInt32BE(116, 20);
  assert.deepEqual(readPngDimensions(fakePng), { width: 784, height: 116 });
  assert.equal(readPngDimensions(Buffer.from('not-a-png')), null);

  // extract-dom.js MCP evaluate script compiles syntactically as standalone JS
  const mcpExpr = getMcpEvaluateScript({ width: 1920, height: 1080 });
  assert.ok(mcpExpr.includes('extractDomSnapshot'));
  assert.doesNotThrow(() => new Function(`return (${extractDomSnapshot.toString()});`));

  // End-to-end offline --project run into isolated temp dir with pre-existing pack.json
  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'bring-ui-import-test-'));
  try {
    const rawCommon = path.join(tmpDir, 'raw_assets', 'common');
    fs.mkdirSync(rawCommon, { recursive: true });
    fs.writeFileSync(
      path.join(rawCommon, 'pack.json'),
      JSON.stringify({
        compression: 'brotli',
        sprites: [{ path: 'props/crate.png', name: 'props/crate' }],
      }),
      'utf8'
    );

    const runRes = await runImport(
      parseCliArgs([
        '--dom-json',
        path.join(EXAMPLES_DIR, 'main_menu.snapshot.json'),
        '--project',
        tmpDir,
        '--bundle',
        'common',
      ])
    );
    assert.equal(runRes.ok, true);

    const outUiPath = path.join(tmpDir, 'assets', 'ui', 'main_menu.ui.json');
    const outPackPath = path.join(rawCommon, 'pack.json');
    assert.ok(fs.existsSync(outUiPath));
    assert.ok(fs.existsSync(outPackPath));

    // Verify UTF-8 without BOM
    const uiBuf = fs.readFileSync(outUiPath);
    assert.ok(!(uiBuf[0] === 0xef && uiBuf[1] === 0xbb && uiBuf[2] === 0xbf));

    // Verify existing crate sprite preserved alongside new UI sprites!
    const mergedPack = JSON.parse(fs.readFileSync(outPackPath, 'utf8'));
    assert.ok(mergedPack.sprites.some((s) => s.name === 'props/crate'));
    assert.ok(mergedPack.sprites.some((s) => s.path.startsWith('ui/')));
  } finally {
    fs.rmSync(tmpDir, { recursive: true, force: true });
  }
});

test('Percentage border-radius (50% circle), live bakedAssets deduplication, and explicit --width/--height override', async () => {
  // 1. 50% circle dot in shader mode -> radius = min(20, 20) * 0.5 = 10
  const circle = makeNode({
    extractIndex: 0,
    rect: { x: 0, y: 0, width: 20, height: 20 },
    data: { id: 'circle_dot', render: 'shader' },
    computed: {
      backgroundColor: '#34d399',
      borderTopLeftRadius: '50%',
      borderTopRightRadius: '50%',
      borderBottomRightRadius: '50%',
      borderBottomLeftRadius: '50%',
    },
  });
  const circleCompiled = compileDomToBring(
    { schemaVersion: 1, name: 'Circle', viewport: { width: 20, height: 20 }, root: circle },
    { bakeScale: 2 }
  );
  assert.equal(circleCompiled.uiJson.nodes[0].shader, BUILTIN_UI_SHADERS.RoundedPanel);
  assert.equal(circleCompiled.uiJson.nodes[0].style.shaderParams[0], 10);

  // 2. Live bakedAssets Map deduplication across two buttons sharing identical PNG hash
  const btnA = makeNode({
    extractIndex: 1,
    tag: 'button',
    text: 'ACCEPT',
    rect: { x: 0, y: 0, width: 200, height: 48 },
    data: { id: 'btn_accept' },
    authored: { width: '200px', height: '48px' },
    computed: {
      backgroundColor: 'rgb(14, 165, 233)',
      borderTopLeftRadius: '10px',
      borderTopRightRadius: '10px',
      borderBottomRightRadius: '10px',
      borderBottomLeftRadius: '10px',
      borderTopWidth: '2px',
      borderRightWidth: '2px',
      borderBottomWidth: '2px',
      borderLeftWidth: '2px',
      borderTopStyle: 'solid',
      borderRightStyle: 'solid',
      borderBottomStyle: 'solid',
      borderLeftStyle: 'solid',
    },
  });
  const btnB = makeNode({
    ...btnA,
    extractIndex: 2,
    text: 'CANCEL',
    rect: { x: 0, y: 60, width: 200, height: 48 },
    data: { id: 'btn_cancel' },
  });
  const container = makeNode({
    extractIndex: 0,
    rect: { x: 0, y: 0, width: 400, height: 200 },
    data: { id: 'dialog' },
    computed: { display: 'flex', flexDirection: 'column', rowGap: '12px' },
    children: [btnA, btnB],
  });

  const sharedBaked = {
    atlasRegion: 'ui/btn_accept_deadbeef',
    relPath: 'ui/btn_accept_deadbeef.png',
    pixelWidth: 400,
    pixelHeight: 96,
    hash: 'deadbeef00000000',
  };
  const bakedAssets = new Map([
    [1, sharedBaked],
    [2, sharedBaked],
  ]);

  const liveRes = compileDomToBring(
    { schemaVersion: 1, name: 'Live Dedup', viewport: { width: 400, height: 200 }, root: container },
    { bakeScale: 2, bakedAssets }
  );
  assert.deepEqual(liveRes.errors, []);
  assert.equal(liveRes.uiJson.nodes[1].atlasRegion, 'ui/btn_accept_deadbeef');
  assert.equal(liveRes.uiJson.nodes[2].atlasRegion, 'ui/btn_accept_deadbeef');
  assert.equal(liveRes.uiJson.nodes[1].style.sliceScale, 0.5);
  assert.deepEqual(liveRes.uiJson.nodes[1].style.backgroundColor, [1, 1, 1, 1]);
  assert.equal(liveRes.packSprites.length, 1);
  assert.deepEqual(liveRes.packSprites[0].slice, [24, 24, 24, 24]);

  // 3. Explicit --width / --height override in offline --dom-json --dry-run mode
  const cliRes = await runImport(
    parseCliArgs([
      '--dom-json',
      path.join(EXAMPLES_DIR, 'main_menu.snapshot.json'),
      '--width',
      '1280',
      '--height',
      '720',
      '--dry-run',
    ])
  );
  assert.equal(cliRes.compiled.uiJson.referenceWidth, 1280);
  assert.equal(cliRes.compiled.uiJson.referenceHeight, 720);
});

test('Regression: gradient angle parity with ui_gradient.hlsl, hand-authored atlasRegion, compound <button>, and path safety', () => {
  // 1. Gradient angle parity with ui_gradient.hlsl dir = float2(sin(angle), cos(angle))
  const g180 = parseCssLinearGradient('linear-gradient(180deg, #fff, #000)');
  const g90 = parseCssLinearGradient('linear-gradient(90deg, #fff, #000)');
  const g135 = parseCssLinearGradient('linear-gradient(135deg, #fff, #000)');
  const g270 = parseCssLinearGradient('linear-gradient(270deg, #fff, #000)');
  const g0 = parseCssLinearGradient('linear-gradient(0deg, #fff, #000)');
  assert.ok(Math.abs(g180.bringAngleRad - 0) < 1e-4);
  assert.ok(Math.abs(g90.bringAngleRad - Math.PI / 2) < 1e-3);
  assert.ok(Math.abs(g135.bringAngleRad - Math.PI / 4) < 1e-3);
  assert.ok(Math.abs(g270.bringAngleRad - -Math.PI / 2) < 1e-3);
  assert.ok(Math.abs(g0.bringAngleRad - Math.PI) < 1e-3);

  // 2. Hand-authored data-ui-atlas-region preserves pack.json, sliceScale=1, and works with data-ui-shader without baking
  const handAuthoredRoot = makeNode({
    extractIndex: 0,
    rect: { x: 0, y: 0, width: 600, height: 400 },
    data: { id: 'hand_root' },
    computed: { display: 'flex', flexDirection: 'column', rowGap: '12px' },
    children: [
      makeNode({
        extractIndex: 1,
        rect: { x: 0, y: 0, width: 320, height: 120 },
        data: { id: 'hand_panel', atlasRegion: 'ui/hand_panel' },
        authored: { width: '320px', height: '120px' },
        computed: {
          backgroundColor: 'rgb(20, 30, 50)',
          borderTopLeftRadius: '12px',
          borderTopRightRadius: '12px',
          borderBottomRightRadius: '12px',
          borderBottomLeftRadius: '12px',
        },
      }),
      makeNode({
        extractIndex: 2,
        tag: 'button',
        text: 'SHINE',
        rect: { x: 0, y: 132, width: 240, height: 50 },
        data: {
          id: 'hand_sheen_btn',
          atlasRegion: 'ui/hand_btn',
          shader: 'builtin/ui_sheen',
        },
        authored: { width: '240px', height: '50px' },
        computed: {
          backgroundImage: 'linear-gradient(180deg, #0ea5e9, #0369a1)',
          borderTopLeftRadius: '10px',
          borderTopRightRadius: '10px',
          borderBottomRightRadius: '10px',
          borderBottomLeftRadius: '10px',
        },
      }),
    ],
  });

  const handTargets = planBakeTargets(
    { schemaVersion: 1, name: 'Hand', viewport: { width: 600, height: 400 }, root: handAuthoredRoot },
    { renderMode: 'auto', bakeScale: 2 }
  );
  assert.equal(handTargets.length, 0);

  const handRes = compileDomToBring(
    { schemaVersion: 1, name: 'Hand', viewport: { width: 600, height: 400 }, root: handAuthoredRoot },
    { renderMode: 'auto', bakeScale: 2 }
  );
  assert.deepEqual(handRes.errors, []);
  assert.equal(handRes.packSprites.length, 0);
  assert.equal(handRes.stats.bakedNodeCount, 0);
  assert.equal(handRes.stats.solidNodeCount, 0);
  assert.equal(handRes.uiJson.nodes[1].atlasRegion, 'ui/hand_panel');
  assert.equal(handRes.uiJson.nodes[1].style.sliceScale, 1);
  assert.equal(handRes.uiJson.nodes[2].atlasRegion, 'ui/hand_btn');
  assert.equal(handRes.uiJson.nodes[2].shader, BUILTIN_UI_SHADERS.Sheen);
  assert.equal(handRes.uiJson.nodes[2].style.sliceScale, 1);

  // Merging empty packSprites keeps existing hand-authored 9-slice intact
  const existingPack = {
    compression: 'brotli',
    sprites: [{ path: 'ui/hand_panel.png', name: 'ui/hand_panel', slice: [16, 16, 16, 16] }],
  };
  const merged = mergePackManifest(existingPack, handRes.packSprites);
  assert.deepEqual(merged.sprites[0].slice, [16, 16, 16, 16]);

  // 3. Compound <button> containing <svg> + <span> maps to Container (preserving children + warning)
  const compoundRoot = makeNode({
    extractIndex: 0,
    rect: { x: 0, y: 0, width: 400, height: 100 },
    data: { id: 'btn_wrap' },
    computed: { display: 'flex', flexDirection: 'row' },
    children: [
      makeNode({
        extractIndex: 1,
        tag: 'button',
        text: '',
        rect: { x: 0, y: 0, width: 200, height: 48 },
        data: { id: 'icon_btn' },
        authored: { width: '200px', height: '48px' },
        computed: { display: 'flex', flexDirection: 'row', alignItems: 'center', columnGap: '8px' },
        children: [
          makeNode({
            extractIndex: 2,
            tag: 'svg',
            isSvg: true,
            rect: { x: 8, y: 12, width: 24, height: 24 },
            data: { id: 'btn_ico' },
          }),
          makeNode({
            extractIndex: 3,
            tag: 'span',
            text: 'INVENTORY',
            rect: { x: 40, y: 14, width: 120, height: 20 },
            data: { id: 'btn_txt' },
          }),
        ],
      }),
    ],
  });
  const compoundRes = compileDomToBring(
    { schemaVersion: 1, name: 'Compound', viewport: { width: 400, height: 100 }, root: compoundRoot },
    { bakeScale: 2 }
  );
  assert.deepEqual(compoundRes.errors, []);
  const byId = Object.fromEntries(compoundRes.uiJson.nodes.map((n) => [n.id, n]));
  assert.equal(byId.icon_btn.kind, 'Container');
  assert.equal(byId.btn_ico.kind, 'Image');
  assert.equal(byId.btn_ico.parentIndex, 1);
  assert.equal(byId.btn_txt.kind, 'Label');
  assert.equal(byId.btn_txt.text, 'INVENTORY');
  assert.equal(byId.btn_txt.parentIndex, 1);
  assert.ok(compoundRes.warnings.some((w) => w.includes('icon_btn') && w.includes('Container')));

  // 4. Path safety: reject drive paths, absolute paths, `..` segments, null bytes, bad names, bad --bundle; allow `a..b.png`
  const safeMerge = mergePackManifest(null, [{ path: 'ui/a..b.png', name: 'ui/a..b' }]);
  assert.equal(safeMerge.sprites[0].path, 'ui/a..b.png');
  assert.throws(() => mergePackManifest(null, [{ path: 'C:/evil.png', name: 'evil' }]));
  assert.throws(() => mergePackManifest(null, [{ path: 'C:\\evil.png', name: 'evil' }]));
  assert.throws(() => mergePackManifest(null, [{ path: '/etc/passwd.png', name: 'evil' }]));
  assert.throws(() => mergePackManifest(null, [{ path: 'ui/../escape.png', name: 'escape' }]));
  assert.throws(() => mergePackManifest(null, [{ path: 'ui/ok.png', name: '../bad_name' }]));
  assert.throws(() => mergePackManifest(null, [{ path: 'ui/ok.png', name: 'C:/bad_name' }]));
  assert.throws(() => mergePackManifest(null, [{ path: 'ui/bad\0.png', name: 'bad' }]));

  assert.throws(() => parseCliArgs(['--dom-json', 'x.json', '--bundle', '../evil']));
  assert.throws(() => parseCliArgs(['--dom-json', 'x.json', '--bundle', 'a/b']));
  assert.throws(() => parseCliArgs(['--dom-json', 'x.json', '--bundle', 'a\\b']));
  assert.throws(() => parseCliArgs(['--dom-json', 'x.json', '--bundle', 'C:ui']));
  assert.doesNotThrow(() => parseCliArgs(['--dom-json', 'x.json', '--bundle', 'ui_common']));
});
