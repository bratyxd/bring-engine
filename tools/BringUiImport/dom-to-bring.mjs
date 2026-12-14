/**
 * Bring Engine — Pure Deterministic DOM Snapshot -> Bring Engine `.ui.json` & `pack.json` Compiler.
 * Zero browser dependencies; 100% unit-testable in Node.js >= 18.
 */

import { createHash } from 'node:crypto';

export const BUILTIN_UI_SHADERS = Object.freeze({
  RoundedPanel: 'builtin/ui_rounded_panel',
  Gradient: 'builtin/ui_gradient',
  Sheen: 'builtin/ui_sheen',
  RadialFill: 'builtin/ui_radial_fill',
});

const PROCEDURAL_SHADERS = new Set([
  BUILTIN_UI_SHADERS.RoundedPanel,
  BUILTIN_UI_SHADERS.Gradient,
]);

const VALID_SCALE_MODES = new Set([
  'ConstantPixelSize',
  'Expand',
  'MatchWidthOrHeight',
  'Shrink',
]);

const VALID_NODE_KINDS = new Set([
  'Container',
  'ScrollArea',
  'Label',
  'Image',
  'Button',
  'Toggle',
  'Slider',
  'ProgressBar',
  'TextInput',
]);

const CONTAINER_KINDS = new Set(['Container', 'ScrollArea']);

const VALID_DIRECTIONS = new Set(['Column', 'Row', 'Overlay', 'Grid']);
const VALID_SIZING_MODES = new Set(['Fit', 'Fixed', 'Grow', 'Percent']);
const VALID_ALIGNS = new Set(['Start', 'Center', 'End', 'Stretch']);
const VALID_JUSTIFIES = new Set(['Start', 'Center', 'End', 'SpaceBetween']);
const VALID_ANCHORS = new Set([
  'None',
  'TopLeft',
  'TopCenter',
  'TopRight',
  'MiddleLeft',
  'Center',
  'MiddleRight',
  'BottomLeft',
  'BottomCenter',
  'BottomRight',
]);
const VALID_TEXT_ALIGN_H = new Set(['Left', 'Center', 'Right']);
const VALID_TEXT_ALIGN_V = new Set(['Top', 'Middle', 'Bottom']);
const VALID_BLEND_MODES = new Set(['AlphaBlend', 'AlphaCutout', 'Additive']);

const NAMED_COLORS = Object.freeze({
  transparent: [0, 0, 0, 0],
  black: [0, 0, 0, 1],
  white: [1, 1, 1, 1],
  red: [1, 0, 0, 1],
  green: [0, 0.502, 0, 1],
  lime: [0, 1, 0, 1],
  blue: [0, 0, 1, 1],
  cyan: [0, 1, 1, 1],
  aqua: [0, 1, 1, 1],
  yellow: [1, 1, 0, 1],
  gold: [1, 0.8431, 0, 1],
  orange: [1, 0.6471, 0, 1],
  magenta: [1, 0, 1, 1],
  purple: [0.502, 0, 0.502, 1],
  gray: [0.502, 0.502, 0.502, 1],
  grey: [0.502, 0.502, 0.502, 1],
});

const DEFAULT_FOCUSED_BORDER_COLOR = [0.35, 0.85, 1, 1];
const DEFAULT_ACCENT_COLOR = [0.25, 0.72, 0.98, 1];
const DEFAULT_DISABLED_COLOR = [0.45, 0.48, 0.54, 0.75];

function roundN(value, decimals = 4) {
  if (!Number.isFinite(value)) {
    return 0;
  }
  const factor = 10 ** decimals;
  const r = Math.round(value * factor) / factor;
  return Object.is(r, -0) ? 0 : r;
}

function clamp(value, min, max) {
  if (!Number.isFinite(value)) {
    return min;
  }
  return Math.min(max, Math.max(min, value));
}

function clamp01(value) {
  return clamp(value, 0, 1);
}

function parsePx(raw) {
  if (typeof raw === 'number') {
    return Number.isFinite(raw) ? raw : 0;
  }
  if (!raw || raw === 'none' || raw === 'auto' || raw === 'normal') {
    return 0;
  }
  const n = parseFloat(String(raw));
  return Number.isFinite(n) ? n : 0;
}

function parseRadiusPx(raw, refWidth, refHeight) {
  if (typeof raw === 'number') {
    return Number.isFinite(raw) ? Math.max(0, raw) : 0;
  }
  if (!raw || raw === 'none' || raw === 'auto') {
    return 0;
  }
  const token = String(raw).trim().split(/\s+/)[0];
  if (!token) {
    return 0;
  }
  const val = parseFloat(token);
  if (!Number.isFinite(val) || val <= 0) {
    return 0;
  }
  if (token.endsWith('%')) {
    const minDim = Math.max(0, Math.min(Number(refWidth) || 0, Number(refHeight) || 0));
    return (val / 100) * minDim;
  }
  return val;
}

function parseOptionalBool(raw) {
  if (raw === null || raw === undefined || raw === '') {
    return null;
  }
  if (typeof raw === 'boolean') {
    return raw;
  }
  const s = String(raw).trim().toLowerCase();
  if (s === 'true' || s === '1' || s === 'yes') {
    return true;
  }
  if (s === 'false' || s === '0' || s === 'no') {
    return false;
  }
  return null;
}

function parseOptionalFloat(raw) {
  if (raw === null || raw === undefined || raw === '') {
    return null;
  }
  const n = Number(raw);
  return Number.isFinite(n) ? n : null;
}

function utf8ByteLength(str) {
  return Buffer.byteLength(String(str || ''), 'utf8');
}

function truncateUtf8(str, maxBytes) {
  const text = String(str || '');
  if (utf8ByteLength(text) <= maxBytes) {
    return text;
  }
  let out = '';
  let bytes = 0;
  for (const ch of text) {
    const chBytes = Buffer.byteLength(ch, 'utf8');
    if (bytes + chBytes > maxBytes) {
      break;
    }
    out += ch;
    bytes += chBytes;
  }
  return out;
}

export function normalizePackRelPath(p) {
  if (!p) {
    return '';
  }
  let s = String(p).trim().replace(/\\/g, '/');
  while (s.startsWith('./')) {
    s = s.slice(2);
  }
  while (s.startsWith('/')) {
    s = s.slice(1);
  }
  s = s.replace(/\/{2,}/g, '/');
  return s;
}

export function sanitizeSlug(raw, fallback = 'node') {
  const s = String(raw || '')
    .trim()
    .toLowerCase()
    .replace(/[^a-z0-9_-]+/g, '_')
    .replace(/^_+|_+$/g, '')
    .replace(/_+/g, '_');
  return (s || fallback).slice(0, 40);
}

/**
 * Parses a CSS color string (`#RGB`, `#RGBA`, `#RRGGBB`, `#RRGGBBAA`, `rgb()`, `rgba()`, named)
 * into Bring Engine `[r, g, b, a]` floats in `[0..1]`.
 */
export function parseCssColor(raw, opacityMultiplier = 1) {
  const op = clamp01(Number.isFinite(opacityMultiplier) ? opacityMultiplier : 1);
  if (Array.isArray(raw) && raw.length >= 3) {
    return [
      roundN(clamp01(Number(raw[0]))),
      roundN(clamp01(Number(raw[1]))),
      roundN(clamp01(Number(raw[2]))),
      roundN(clamp01((raw.length >= 4 ? Number(raw[3]) : 1) * op)),
    ];
  }
  if (!raw || typeof raw !== 'string') {
    return [0, 0, 0, 0];
  }
  const s = raw.trim().toLowerCase();
  if (!s || s === 'none' || s === 'transparent') {
    return [0, 0, 0, 0];
  }
  if (NAMED_COLORS[s]) {
    const c = NAMED_COLORS[s];
    return [c[0], c[1], c[2], roundN(clamp01(c[3] * op))];
  }

  if (s.startsWith('#')) {
    const hex = s.slice(1);
    if (hex.length === 3 || hex.length === 4) {
      const r = parseInt(hex[0], 16) / 15;
      const g = parseInt(hex[1], 16) / 15;
      const b = parseInt(hex[2], 16) / 15;
      const a = hex.length === 4 ? parseInt(hex[3], 16) / 15 : 1;
      if ([r, g, b, a].every(Number.isFinite)) {
        return [roundN(r), roundN(g), roundN(b), roundN(clamp01(a * op))];
      }
    } else if (hex.length === 6 || hex.length === 8) {
      const r = parseInt(hex.slice(0, 2), 16) / 255;
      const g = parseInt(hex.slice(2, 4), 16) / 255;
      const b = parseInt(hex.slice(4, 6), 16) / 255;
      const a = hex.length === 8 ? parseInt(hex.slice(6, 8), 16) / 255 : 1;
      if ([r, g, b, a].every(Number.isFinite)) {
        return [roundN(r), roundN(g), roundN(b), roundN(clamp01(a * op))];
      }
    }
    return [0, 0, 0, 0];
  }

  const m = s.match(
    /^rgba?\(\s*([\d.]+%?)\s*[,\s]\s*([\d.]+%?)\s*[,\s]\s*([\d.]+%?)(?:\s*[,/]\s*([\d.]+%?))?\s*\)$/
  );
  if (m) {
    const chan = (tok) => (tok.endsWith('%') ? parseFloat(tok) / 100 : parseFloat(tok) / 255);
    const r = chan(m[1]);
    const g = chan(m[2]);
    const b = chan(m[3]);
    let a = 1;
    if (m[4] !== undefined) {
      a = m[4].endsWith('%') ? parseFloat(m[4]) / 100 : parseFloat(m[4]);
    }
    if ([r, g, b, a].every(Number.isFinite)) {
      return [roundN(clamp01(r)), roundN(clamp01(g)), roundN(clamp01(b)), roundN(clamp01(a * op))];
    }
  }

  return [0, 0, 0, 0];
}

function splitTopLevelCommas(str) {
  const parts = [];
  let depth = 0;
  let start = 0;
  for (let i = 0; i < str.length; i++) {
    const ch = str[i];
    if (ch === '(') {
      depth++;
    } else if (ch === ')') {
      depth = Math.max(0, depth - 1);
    } else if (ch === ',' && depth === 0) {
      parts.push(str.slice(start, i).trim());
      start = i + 1;
    }
  }
  const tail = str.slice(start).trim();
  if (tail) {
    parts.push(tail);
  }
  return parts;
}

/**
 * Parses a CSS `linear-gradient(...)` string into angle & color stops.
 * Returns null if `bgImage` does not contain a linear-gradient.
 */
export function parseCssLinearGradient(bgImage, opacityMultiplier = 1) {
  if (!bgImage || typeof bgImage !== 'string') {
    return null;
  }
  const idx = bgImage.toLowerCase().indexOf('linear-gradient(');
  if (idx < 0) {
    return null;
  }
  let depth = 0;
  let endIdx = -1;
  const startParen = bgImage.indexOf('(', idx);
  for (let i = startParen; i < bgImage.length; i++) {
    if (bgImage[i] === '(') {
      depth++;
    } else if (bgImage[i] === ')') {
      depth--;
      if (depth === 0) {
        endIdx = i;
        break;
      }
    }
  }
  if (endIdx < 0) {
    return null;
  }

  const inner = bgImage.slice(startParen + 1, endIdx);
  const parts = splitTopLevelCommas(inner);
  if (parts.length < 2) {
    return null;
  }

  let angleDeg = 180; // CSS default: top-to-bottom
  let stopStartIndex = 0;
  const first = parts[0].trim().toLowerCase();

  const dirAngles = {
    'to top': 0,
    'to top right': 45,
    'to right top': 45,
    'to right': 90,
    'to bottom right': 135,
    'to right bottom': 135,
    'to bottom': 180,
    'to bottom left': 225,
    'to left bottom': 225,
    'to left': 270,
    'to top left': 315,
    'to left top': 315,
  };

  if (dirAngles[first] !== undefined) {
    angleDeg = dirAngles[first];
    stopStartIndex = 1;
  } else if (/^-?[\d.]+(deg|rad|grad|turn)$/.test(first)) {
    const val = parseFloat(first);
    if (first.endsWith('deg')) {
      angleDeg = val;
    } else if (first.endsWith('rad')) {
      angleDeg = (val * 180) / Math.PI;
    } else if (first.endsWith('grad')) {
      angleDeg = val * 0.9;
    } else if (first.endsWith('turn')) {
      angleDeg = val * 360;
    }
    stopStartIndex = 1;
  }

  const stops = [];
  for (let i = stopStartIndex; i < parts.length; i++) {
    const token = parts[i].trim();
    const colorMatch = token.match(/(rgba?\([^)]*\)|#[0-9a-fA-F]{3,8}|[a-zA-Z]+)/);
    if (colorMatch) {
      const color = parseCssColor(colorMatch[1], opacityMultiplier);
      stops.push({ color, raw: token });
    }
  }

  if (stops.length < 2) {
    return null;
  }

  // ui_gradient.hlsl uses dir = float2(sin(angle), cos(angle)) in Y-down UV space
  // (0 = top-to-bottom, +PI/2 = left-to-right), whereas CSS angleDeg is clockwise from `to top`
  // (180deg = top-to-bottom, 90deg = left-to-right, 135deg = top-left to bottom-right).
  let normDeg = (((180 - angleDeg) % 360) + 360) % 360;
  if (normDeg > 180) {
    normDeg -= 360;
  }
  const bringAngleRad = roundN((normDeg * Math.PI) / 180, 4);

  return {
    angleDeg: roundN(angleDeg, 2),
    bringAngleRad,
    stops,
  };
}

/**
 * Parses CSS `box-shadow` into an array of `{ inset, offsetX, offsetY, blur, spread, color }`.
 */
export function parseCssBoxShadows(boxShadow) {
  if (!boxShadow || typeof boxShadow !== 'string') {
    return [];
  }
  const trimmed = boxShadow.trim();
  if (!trimmed || trimmed === 'none') {
    return [];
  }

  const rawItems = splitTopLevelCommas(trimmed);
  const shadows = [];
  for (const item of rawItems) {
    let inset = false;
    let color = [0, 0, 0, 0.5];
    // Extract color function or hex before splitting lengths
    let working = item;
    const colorFnMatch = working.match(/rgba?\([^)]*\)/i);
    if (colorFnMatch) {
      color = parseCssColor(colorFnMatch[0]);
      working = working.replace(colorFnMatch[0], ' ');
    }
    const tokens = working.trim().split(/\s+/).filter(Boolean);
    const lengths = [];
    for (const tok of tokens) {
      if (tok.toLowerCase() === 'inset') {
        inset = true;
      } else if (/^-?[\d.]+(px)?$/i.test(tok)) {
        lengths.push(parseFloat(tok));
      } else if (tok.startsWith('#') || NAMED_COLORS[tok.toLowerCase()]) {
        color = parseCssColor(tok);
      }
    }
    if (lengths.length >= 2) {
      shadows.push({
        inset,
        offsetX: lengths[0] || 0,
        offsetY: lengths[1] || 0,
        blur: Math.max(0, lengths[2] || 0),
        spread: lengths[3] || 0,
        color,
      });
    }
  }
  return shadows;
}

function colorLuminance(rgba) {
  return 0.2126 * rgba[0] + 0.7152 * rgba[1] + 0.0722 * rgba[2];
}

function adjustColorBrightness(rgba, delta) {
  return [
    roundN(clamp01(rgba[0] + delta)),
    roundN(clamp01(rgba[1] + delta)),
    roundN(clamp01(rgba[2] + delta)),
    roundN(clamp01(rgba[3])),
  ];
}

function clampNineSliceToPixels(L, B, R, T, pixelW, pixelH) {
  let outL = Math.max(0, Math.round(L));
  let outB = Math.max(0, Math.round(B));
  let outR = Math.max(0, Math.round(R));
  let outT = Math.max(0, Math.round(T));

  const safeW = Math.max(1, Math.round(pixelW || 1));
  const safeH = Math.max(1, Math.round(pixelH || 1));

  if (safeW <= 1) {
    outL = 0;
    outR = 0;
  } else if (outL + outR >= safeW) {
    const maxSum = safeW >= 4 ? safeW - 2 : safeW - 1;
    const scale = maxSum / (outL + outR);
    outL = Math.floor(outL * scale);
    outR = Math.floor(outR * scale);
    while (outL + outR >= safeW && (outL > 0 || outR > 0)) {
      if (outL >= outR && outL > 0) {
        outL--;
      } else if (outR > 0) {
        outR--;
      }
    }
  }

  if (safeH <= 1) {
    outT = 0;
    outB = 0;
  } else if (outT + outB >= safeH) {
    const maxSum = safeH >= 4 ? safeH - 2 : safeH - 1;
    const scale = maxSum / (outT + outB);
    outT = Math.floor(outT * scale);
    outB = Math.floor(outB * scale);
    while (outT + outB >= safeH && (outT > 0 || outB > 0)) {
      if (outT >= outB && outT > 0) {
        outT--;
      } else if (outB > 0) {
        outB--;
      }
    }
  }

  return [outL, outB, outR, outT];
}

/**
 * Computes Bring Engine 9-slice borders `[Left, Bottom, Right, Top]` in source PNG pixels.
 * Automatically scales CSS border-radius + border-width + box-shadow spread by `bakeScale`,
 * clamps strictly so `L + R < pixelW` and `T + B < pixelH`, and returns `[0,0,0,0]` for icons/SVGs.
 */
export function computeNineSliceBorders(node, opts = {}) {
  const bakeScale = Number.isFinite(opts.bakeScale) && opts.bakeScale > 0 ? opts.bakeScale : 2;
  const cssW = Math.max(1, Number(node?.rect?.width) || 1);
  const cssH = Math.max(1, Number(node?.rect?.height) || 1);
  const pixelW = Math.max(1, Math.round(opts.pixelWidth || cssW * bakeScale));
  const pixelH = Math.max(1, Math.round(opts.pixelHeight || cssH * bakeScale));

  const data = node?.data || {};
  const cs = node?.computed || {};
  const kind = opts.kind || inferNodeKind(node);

  // Explicit `data-ui-slice="L,B,R,T"` (CSS px -> scaled to PNG px) or `"none"`/`"0"`.
  if (data.slice !== null && data.slice !== undefined && data.slice !== '') {
    const raw = String(data.slice).trim().toLowerCase();
    if (raw === 'none' || raw === 'false' || raw === '0') {
      return [0, 0, 0, 0];
    }
    const parts = raw
      .split(/[,\s]+/)
      .filter(Boolean)
      .map(Number);
    if (parts.length === 1 && Number.isFinite(parts[0])) {
      const v = Math.max(0, parts[0]) * bakeScale;
      return clampNineSliceToPixels(v, v, v, v, pixelW, pixelH);
    }
    if (parts.length === 4 && parts.every(Number.isFinite)) {
      return clampNineSliceToPixels(
        Math.max(0, parts[0]) * bakeScale,
        Math.max(0, parts[1]) * bakeScale,
        Math.max(0, parts[2]) * bakeScale,
        Math.max(0, parts[3]) * bakeScale,
        pixelW,
        pixelH
      );
    }
  }

  // Icons / SVGs / <img> default to simple non-sliced sprites unless explicitly sliced.
  if (node?.isSvg || node?.isImg || kind === 'Image') {
    return [0, 0, 0, 0];
  }

  const maxRad = Math.min(cssW, cssH) * 0.5;
  const rTL = Math.min(maxRad, parseRadiusPx(cs.borderTopLeftRadius, cssW, cssH));
  const rTR = Math.min(maxRad, parseRadiusPx(cs.borderTopRightRadius, cssW, cssH));
  const rBR = Math.min(maxRad, parseRadiusPx(cs.borderBottomRightRadius, cssW, cssH));
  const rBL = Math.min(maxRad, parseRadiusPx(cs.borderBottomLeftRadius, cssW, cssH));

  const radL = Math.max(rTL, rBL);
  const radR = Math.max(rTR, rBR);
  const radT = Math.max(rTL, rTR);
  const radB = Math.max(rBL, rBR);

  const bwL = cs.borderLeftStyle !== 'none' ? Math.max(0, parsePx(cs.borderLeftWidth)) : 0;
  const bwR = cs.borderRightStyle !== 'none' ? Math.max(0, parsePx(cs.borderRightWidth)) : 0;
  const bwT = cs.borderTopStyle !== 'none' ? Math.max(0, parsePx(cs.borderTopWidth)) : 0;
  const bwB = cs.borderBottomStyle !== 'none' ? Math.max(0, parsePx(cs.borderBottomWidth)) : 0;

  let shL = 0;
  let shR = 0;
  let shT = 0;
  let shB = 0;
  const shadows = parseCssBoxShadows(cs.boxShadow);
  for (const s of shadows) {
    if (s.inset) {
      const spread = Math.max(0, s.spread);
      const blurPad = Math.ceil(s.blur * 0.5);
      shL = Math.max(shL, Math.max(0, s.offsetX) + blurPad + spread);
      shR = Math.max(shR, Math.max(0, -s.offsetX) + blurPad + spread);
      shT = Math.max(shT, Math.max(0, s.offsetY) + blurPad + spread);
      shB = Math.max(shB, Math.max(0, -s.offsetY) + blurPad + spread);
    } else if (s.spread > 0) {
      shL = Math.max(shL, s.spread);
      shR = Math.max(shR, s.spread);
      shT = Math.max(shT, s.spread);
      shB = Math.max(shB, s.spread);
    }
  }

  const cssL = Math.ceil(radL + bwL + shL);
  const cssB = Math.ceil(radB + bwB + shB);
  const cssR = Math.ceil(radR + bwR + shR);
  const cssT = Math.ceil(radT + bwT + shT);

  if (cssL === 0 && cssB === 0 && cssR === 0 && cssT === 0) {
    return [0, 0, 0, 0];
  }

  return clampNineSliceToPixels(
    cssL * bakeScale,
    cssB * bakeScale,
    cssR * bakeScale,
    cssT * bakeScale,
    pixelW,
    pixelH
  );
}

function normalizeAnchorName(raw) {
  if (!raw) {
    return null;
  }
  const key = String(raw).trim().toLowerCase().replace(/[\s-]+/g, '_');
  const map = {
    none: 'None',
    topleft: 'TopLeft',
    top_left: 'TopLeft',
    topcenter: 'TopCenter',
    top_center: 'TopCenter',
    topright: 'TopRight',
    top_right: 'TopRight',
    middleleft: 'MiddleLeft',
    middle_left: 'MiddleLeft',
    center: 'Center',
    middlecenter: 'Center',
    middle_center: 'Center',
    middleright: 'MiddleRight',
    middle_right: 'MiddleRight',
    bottomleft: 'BottomLeft',
    bottom_left: 'BottomLeft',
    bottomcenter: 'BottomCenter',
    bottom_center: 'BottomCenter',
    bottomright: 'BottomRight',
    bottom_right: 'BottomRight',
  };
  return map[key] || null;
}

/**
 * Converts a CSS Y-down child rect inside a parent's inner content rect into Bring Engine's
 * Y-up `anchor` + `anchorOffset` (`[x, y]`) matching `UiSystem.ResolveAnchoredPos` verbatim.
 */
export function computeAnchorAndOffset(childRect, parentInnerRect, explicitAnchor = null, authoredHints = {}) {
  const PW = Number(parentInnerRect?.width) || 0;
  const PH = Number(parentInnerRect?.height) || 0;
  const w = Number(childRect?.width) || 0;
  const h = Number(childRect?.height) || 0;

  const relLeft = (Number(childRect?.x) || 0) - (Number(parentInnerRect?.x) || 0);
  const relTop = (Number(childRect?.y) || 0) - (Number(parentInnerRect?.y) || 0);
  const distRight = PW - (relLeft + w);
  const distBottom = PH - (relTop + h);

  let anchor = normalizeAnchorName(explicitAnchor);
  if (!anchor || anchor === 'None') {
    const centerXErr = Math.abs(relLeft + w * 0.5 - PW * 0.5);
    const centerYErr = Math.abs(relTop + h * 0.5 - PH * 0.5);

    const hasAuthLeft = authoredHints?.left && authoredHints.left !== 'auto';
    const hasAuthRight = authoredHints?.right && authoredHints.right !== 'auto';
    const hasAuthTop = authoredHints?.top && authoredHints.top !== 'auto';
    const hasAuthBottom = authoredHints?.bottom && authoredHints.bottom !== 'auto';

    let horiz;
    if (centerXErr <= 2 && !(hasAuthLeft && !hasAuthRight && !String(authoredHints.left).includes('50%'))) {
      horiz = 'Center';
    } else if (hasAuthRight && !hasAuthLeft) {
      horiz = 'Right';
    } else if (hasAuthLeft && !hasAuthRight) {
      horiz = 'Left';
    } else if (distRight < relLeft) {
      horiz = 'Right';
    } else {
      horiz = 'Left';
    }

    let vert;
    if (centerYErr <= 2 && !(hasAuthTop && !hasAuthBottom && !String(authoredHints.top).includes('50%'))) {
      vert = 'Middle';
    } else if (hasAuthBottom && !hasAuthTop) {
      vert = 'Bottom';
    } else if (hasAuthTop && !hasAuthBottom) {
      vert = 'Top';
    } else if (distBottom < relTop) {
      vert = 'Bottom';
    } else {
      vert = 'Top';
    }

    anchor = vert === 'Middle' && horiz === 'Center' ? 'Center' : `${vert}${horiz}`;
  }

  // Bring Engine Y-up child bottom-left relative to parent inner bottom-left:
  const xBring = relLeft;
  const yBring = PH - relTop - h;

  let baseX = 0;
  if (anchor === 'TopCenter' || anchor === 'Center' || anchor === 'BottomCenter') {
    baseX = (PW - w) * 0.5;
  } else if (anchor === 'TopRight' || anchor === 'MiddleRight' || anchor === 'BottomRight') {
    baseX = PW - w;
  }

  let baseY = 0;
  if (anchor === 'TopLeft' || anchor === 'TopCenter' || anchor === 'TopRight') {
    baseY = PH - h;
  } else if (anchor === 'MiddleLeft' || anchor === 'Center' || anchor === 'MiddleRight') {
    baseY = (PH - h) * 0.5;
  }

  const rawOffX = xBring - baseX;
  const rawOffY = yBring - baseY;

  const offsetX = Math.abs(rawOffX) < 0.005 ? 0 : roundN(rawOffX, 2);
  const offsetY = Math.abs(rawOffY) < 0.005 ? 0 : roundN(rawOffY, 2);

  return {
    anchor,
    anchorOffset: [offsetX, offsetY],
  };
}

function normalizeNodeKind(raw) {
  if (!raw) {
    return null;
  }
  const key = String(raw).trim().toLowerCase().replace(/[\s-]+/g, '_');
  const map = {
    container: 'Container',
    panel: 'Container',
    scrollarea: 'ScrollArea',
    scroll_area: 'ScrollArea',
    label: 'Label',
    text: 'Label',
    image: 'Image',
    icon: 'Image',
    button: 'Button',
    toggle: 'Toggle',
    checkbox: 'Toggle',
    switch: 'Toggle',
    slider: 'Slider',
    progressbar: 'ProgressBar',
    progress_bar: 'ProgressBar',
    textinput: 'TextInput',
    text_input: 'TextInput',
  };
  return map[key] || null;
}

export function inferNodeKind(node) {
  const dataKind = normalizeNodeKind(node?.data?.kind);
  if (dataKind) {
    return dataKind;
  }
  const tag = (node?.tag || '').toLowerCase();
  const role = (node?.role || '').toLowerCase();
  const inputType = (node?.inputType || '').toLowerCase();
  const cs = node?.computed || {};

  if (tag === '#text') {
    return 'Label';
  }
  if (node?.isSvg || node?.isImg || tag === 'svg' || tag === 'img' || tag === 'canvas') {
    return 'Image';
  }
  const hasChildren = Array.isArray(node?.children) && node.children.length > 0;
  if (tag === 'button' || role === 'button') {
    return hasChildren ? 'Container' : 'Button';
  }
  if (tag === 'input') {
    if (inputType === 'checkbox') {
      return 'Toggle';
    }
    if (inputType === 'range') {
      return 'Slider';
    }
    return 'TextInput';
  }
  if (tag === 'textarea') {
    return 'TextInput';
  }
  if (tag === 'progress' || role === 'progressbar') {
    return 'ProgressBar';
  }
  if (role === 'checkbox' || role === 'switch') {
    return 'Toggle';
  }
  if (role === 'slider') {
    return 'Slider';
  }
  if (tag === 'label' && node?.checked !== null && node?.checked !== undefined) {
    return 'Toggle';
  }
  if (cs.overflowY === 'auto' || cs.overflowY === 'scroll') {
    return 'ScrollArea';
  }
  if (!hasChildren && node?.text && String(node.text).trim().length > 0) {
    return 'Label';
  }
  return 'Container';
}

function normalizeScaleMode(raw) {
  if (!raw) {
    return null;
  }
  const key = String(raw).trim().toLowerCase().replace(/[\s_-]+/g, '');
  const map = {
    constantpixelsize: 'ConstantPixelSize',
    expand: 'Expand',
    matchwidthorheight: 'MatchWidthOrHeight',
    shrink: 'Shrink',
  };
  return map[key] || null;
}

function normalizeDirection(raw) {
  if (!raw) {
    return null;
  }
  const key = String(raw).trim().toLowerCase();
  const map = {
    column: 'Column',
    row: 'Row',
    overlay: 'Overlay',
    grid: 'Grid',
  };
  return map[key] || null;
}

function normalizeBlendMode(raw) {
  if (!raw) {
    return null;
  }
  const key = String(raw).trim().toLowerCase().replace(/[\s_-]+/g, '');
  const map = {
    alphablend: 'AlphaBlend',
    alphacutout: 'AlphaCutout',
    additive: 'Additive',
  };
  return map[key] || null;
}

function parseExplicitShaderParams(raw) {
  if (!raw) {
    return null;
  }
  if (Array.isArray(raw)) {
    const nums = [0, 0, 0, 0];
    for (let i = 0; i < Math.min(4, raw.length); i++) {
      nums[i] = Number.isFinite(Number(raw[i])) ? roundN(Number(raw[i]), 4) : 0;
    }
    return nums;
  }
  const parts = String(raw)
    .split(/[,\s]+/)
    .filter(Boolean)
    .map(Number);
  if (parts.length === 0 || !parts.some(Number.isFinite)) {
    return null;
  }
  return [
    Number.isFinite(parts[0]) ? roundN(parts[0], 4) : 0,
    Number.isFinite(parts[1]) ? roundN(parts[1], 4) : 0,
    Number.isFinite(parts[2]) ? roundN(parts[2], 4) : 0,
    Number.isFinite(parts[3]) ? roundN(parts[3], 4) : 0,
  ];
}

function parseExplicitUiSize(raw) {
  if (!raw) {
    return null;
  }
  const s = String(raw).trim().toLowerCase();
  if (s === 'fit') {
    return { mode: 'Fit', value: 0 };
  }
  if (s.startsWith('fit:')) {
    const v = parseFloat(s.slice(4));
    return { mode: 'Fit', value: Number.isFinite(v) ? roundN(Math.max(0, v), 2) : 0 };
  }
  if (s === 'grow') {
    return { mode: 'Grow', value: 1 };
  }
  if (s.startsWith('grow:')) {
    const v = parseFloat(s.slice(5));
    return { mode: 'Grow', value: Number.isFinite(v) && v > 0 ? roundN(v, 4) : 1 };
  }
  if (s.endsWith('%')) {
    const pct = parseFloat(s.slice(0, -1));
    if (Number.isFinite(pct)) {
      return { mode: 'Percent', value: roundN(clamp01(pct / 100), 4) };
    }
  }
  const px = parseFloat(s);
  if (Number.isFinite(px)) {
    return { mode: 'Fixed', value: roundN(Math.max(0, px), 2) };
  }
  return null;
}

function hasVisualCssChrome(node) {
  if (node?.isSvg || node?.isImg) {
    return true;
  }
  const cs = node?.computed || {};
  if (cs.backgroundImage && cs.backgroundImage !== 'none') {
    return true;
  }
  if (cs.boxShadow && cs.boxShadow !== 'none') {
    return true;
  }
  const cssW = Math.max(0, Number(node?.rect?.width) || 0);
  const cssH = Math.max(0, Number(node?.rect?.height) || 0);
  const radii = [
    parseRadiusPx(cs.borderTopLeftRadius, cssW, cssH),
    parseRadiusPx(cs.borderTopRightRadius, cssW, cssH),
    parseRadiusPx(cs.borderBottomRightRadius, cssW, cssH),
    parseRadiusPx(cs.borderBottomLeftRadius, cssW, cssH),
  ];
  const hasRadius = radii.some((r) => r > 0.5);
  const opacity = parseOptionalFloat(cs.opacity) ?? 1;
  const bg = parseCssColor(cs.backgroundColor, opacity);
  const borders = [
    { style: cs.borderTopStyle, width: parsePx(cs.borderTopWidth), color: parseCssColor(cs.borderTopColor, opacity) },
    { style: cs.borderRightStyle, width: parsePx(cs.borderRightWidth), color: parseCssColor(cs.borderRightColor, opacity) },
    { style: cs.borderBottomStyle, width: parsePx(cs.borderBottomWidth), color: parseCssColor(cs.borderBottomColor, opacity) },
    { style: cs.borderLeftStyle, width: parsePx(cs.borderLeftWidth), color: parseCssColor(cs.borderLeftColor, opacity) },
  ];
  const hasBorder = borders.some((b) => b.style !== 'none' && b.width > 0 && b.color[3] > 0.002);
  if (hasBorder) {
    return true;
  }
  if (hasRadius && bg[3] > 0.002) {
    return true;
  }
  return false;
}

function canUseAnalyticalShader(node) {
  if (node?.isSvg || node?.isImg) {
    return false;
  }
  const cs = node?.computed || {};
  // Complex shadows or radial/conic/multi-image backgrounds need baking.
  if (cs.boxShadow && cs.boxShadow !== 'none') {
    return false;
  }
  if (cs.backgroundImage && cs.backgroundImage !== 'none') {
    const grad = parseCssLinearGradient(cs.backgroundImage);
    if (!grad || grad.stops.length > 2) {
      return false;
    }
    // Check if there are multiple comma-separated background-images
    if (splitTopLevelCommas(cs.backgroundImage).length > 1) {
      return false;
    }
  }
  const cssW = Math.max(0, Number(node?.rect?.width) || 0);
  const cssH = Math.max(0, Number(node?.rect?.height) || 0);
  const radii = [
    parseRadiusPx(cs.borderTopLeftRadius, cssW, cssH),
    parseRadiusPx(cs.borderTopRightRadius, cssW, cssH),
    parseRadiusPx(cs.borderBottomRightRadius, cssW, cssH),
    parseRadiusPx(cs.borderBottomLeftRadius, cssW, cssH),
  ];
  const maxR = Math.max(...radii);
  const minR = Math.min(...radii);
  if (maxR - minR > 1.5) {
    return false;
  }
  return true;
}

/**
 * Resolves rendering strategy (baked PNG vs built-in/custom UI shader vs flat solid)
 * for a single node. Shared between `planBakeTargets` and `compileDomToBring`.
 */
export function resolveNodeRenderStrategy(node, kind, renderMode = 'auto') {
  const data = node?.data || {};
  const cs = node?.computed || {};
  const opacity = parseOptionalFloat(cs.opacity) ?? 1;
  const bg = parseCssColor(cs.backgroundColor, opacity);
  const grad = parseCssLinearGradient(cs.backgroundImage, opacity);
  const explicitShader = data.shader ? data.shader.trim() : '';
  const explicitRender = (data.render || '').trim().toLowerCase();
  const explicitParams = parseExplicitShaderParams(data.shaderParams);
  const explicitBlend = normalizeBlendMode(data.blend);
  const hasChrome = hasVisualCssChrome(node);

  const cssW = Math.max(0, Number(node?.rect?.width) || 0);
  const cssH = Math.max(0, Number(node?.rect?.height) || 0);
  const radii = [
    parseRadiusPx(cs.borderTopLeftRadius, cssW, cssH),
    parseRadiusPx(cs.borderTopRightRadius, cssW, cssH),
    parseRadiusPx(cs.borderBottomRightRadius, cssW, cssH),
    parseRadiusPx(cs.borderBottomLeftRadius, cssW, cssH),
  ];
  const avgRadius = roundN((radii[0] + radii[1] + radii[2] + radii[3]) * 0.25, 2);
  const borderWidths = [
    cs.borderTopStyle !== 'none' ? parsePx(cs.borderTopWidth) : 0,
    cs.borderRightStyle !== 'none' ? parsePx(cs.borderRightWidth) : 0,
    cs.borderBottomStyle !== 'none' ? parsePx(cs.borderBottomWidth) : 0,
    cs.borderLeftStyle !== 'none' ? parsePx(cs.borderLeftWidth) : 0,
  ];
  const avgBorderWidth = roundN((borderWidths[0] + borderWidths[1] + borderWidths[2] + borderWidths[3]) * 0.25, 2);

  function inferRoundedPanelParams() {
    const borderCol = parseCssColor(cs.borderTopColor || cs.borderLeftColor, opacity);
    let rimBoost = 0;
    if (avgBorderWidth > 0 && borderCol[3] > 0.01) {
      const diff = colorLuminance(borderCol) - colorLuminance(bg);
      rimBoost = roundN(clamp(diff * 1.5, -1, 1), 4);
    }
    return [avgRadius, avgBorderWidth, rimBoost, 0];
  }

  function inferGradientParams() {
    if (!grad) {
      return [0, avgRadius, 0.65, 0];
    }
    const startLum = Math.max(0.01, colorLuminance(grad.stops[0].color));
    const endLum = colorLuminance(grad.stops[grad.stops.length - 1].color);
    const factor = roundN(clamp(endLum / startLum, 0.05, 3.0), 4);
    return [grad.bringAngleRad, avgRadius, factor, 0];
  }

  // Case 1: Explicit `data-ui-shader`
  if (explicitShader) {
    const isProcedural = PROCEDURAL_SHADERS.has(explicitShader);
    let needsBake = false;
    if (explicitRender === 'bake') {
      needsBake = true;
    } else if (data.atlasRegion) {
      // Preserve hand-authored atlasRegion without baking a duplicate PNG
      needsBake = false;
    } else if (explicitRender === 'shader' || explicitRender === 'solid') {
      needsBake = false;
    } else if (isProcedural) {
      needsBake = false;
    } else {
      // Overlay/mask shaders (ui_sheen, ui_radial_fill, custom.hlsl) run on top of baked chrome if chrome exists!
      needsBake = hasChrome;
    }

    let shaderParams = explicitParams;
    if (!shaderParams) {
      if (explicitShader === BUILTIN_UI_SHADERS.RoundedPanel) {
        shaderParams = inferRoundedPanelParams();
      } else if (explicitShader === BUILTIN_UI_SHADERS.Gradient) {
        shaderParams = inferGradientParams();
      } else if (explicitShader === BUILTIN_UI_SHADERS.Sheen) {
        shaderParams = [0.6, 0.18, 0.45, 0.35];
      } else if (explicitShader === BUILTIN_UI_SHADERS.RadialFill) {
        const fill = parseOptionalFloat(data.value) ?? node?.value ?? 1;
        shaderParams = [roundN(clamp01(fill), 4), 0, 0, 1];
      } else {
        shaderParams = [0, 0, 0, 0];
      }
    }

    const baseColor =
      !needsBake && explicitShader === BUILTIN_UI_SHADERS.Gradient && grad
        ? grad.stops[0].color
        : bg;

    return {
      mode: needsBake ? 'bake+shader' : 'shader',
      needsBake,
      shader: explicitShader,
      shaderParams,
      blendMode: explicitBlend || 'AlphaBlend',
      baseColor,
    };
  }

  // Case 2: Explicit `data-ui-render="solid"`
  if (explicitRender === 'solid') {
    return {
      mode: 'solid',
      needsBake: false,
      shader: '',
      shaderParams: explicitParams,
      blendMode: explicitBlend,
      baseColor: bg,
    };
  }

  // Case 3: Explicit `data-ui-render="bake"`
  if (explicitRender === 'bake') {
    return {
      mode: 'bake',
      needsBake: true,
      shader: '',
      shaderParams: explicitParams,
      blendMode: explicitBlend,
      baseColor: bg,
    };
  }

  // Case 3b: Hand-authored `data-ui-atlas-region` (unless explicitly forcing bake/shader/solid)
  if (data.atlasRegion && explicitRender !== 'shader') {
    return {
      mode: 'region',
      needsBake: false,
      shader: '',
      shaderParams: explicitParams,
      blendMode: explicitBlend,
      baseColor: [1, 1, 1, roundN(clamp01(opacity))],
    };
  }

  // Case 4: Explicit `data-ui-render="shader"` OR global `--render-mode shader`
  const preferShader = explicitRender === 'shader' || (renderMode === 'shader' && explicitRender !== 'bake');
  if (preferShader && hasChrome && !node?.isSvg && !node?.isImg) {
    if (explicitRender === 'shader' || canUseAnalyticalShader(node)) {
      if (grad) {
        return {
          mode: 'shader',
          needsBake: false,
          shader: BUILTIN_UI_SHADERS.Gradient,
          shaderParams: explicitParams || inferGradientParams(),
          blendMode: explicitBlend || 'AlphaBlend',
          baseColor: grad.stops[0].color,
        };
      }
      if (avgRadius > 0.5 || avgBorderWidth > 0) {
        return {
          mode: 'shader',
          needsBake: false,
          shader: BUILTIN_UI_SHADERS.RoundedPanel,
          shaderParams: explicitParams || inferRoundedPanelParams(),
          blendMode: explicitBlend || 'AlphaBlend',
          baseColor: bg,
        };
      }
    }
  }

  // Case 5: Styled chrome or SVG/img -> auto-bake at 2x HiDPI
  if (hasChrome || kind === 'Image') {
    if (data.atlasRegion) {
      return {
        mode: 'region',
        needsBake: false,
        shader: '',
        shaderParams: explicitParams,
        blendMode: explicitBlend,
        baseColor: [1, 1, 1, 1],
      };
    }
    return {
      mode: 'bake',
      needsBake: true,
      shader: '',
      shaderParams: explicitParams,
      blendMode: explicitBlend,
      baseColor: bg,
    };
  }

  // Case 6: Plain flat solid rectangle (or transparent layout container) -> zero texture overhead
  return {
    mode: 'solid',
    needsBake: false,
    shader: '',
    shaderParams: explicitParams,
    blendMode: explicitBlend,
    baseColor: bg,
  };
}

function makeUniqueId(candidate, usedIds) {
  const base = truncateUtf8(sanitizeSlug(candidate, 'node'), 52);
  let id = base;
  let suffix = 2;
  while (usedIds.has(id)) {
    id = truncateUtf8(`${base}_${suffix}`, 60);
    suffix++;
  }
  usedIds.add(id);
  return id;
}

function computeOfflineChromeHash(node, kind, bakeScale) {
  const cs = node?.computed || {};
  const payload = JSON.stringify({
    kind,
    isSvg: Boolean(node?.isSvg),
    isImg: Boolean(node?.isImg),
    idHint: node?.isSvg || node?.isImg ? (node?.data?.id || node?.id || node?.className || '') : '',
    w: Math.round(Number(node?.rect?.width) || 0),
    h: Math.round(Number(node?.rect?.height) || 0),
    bakeScale,
    bg: cs.backgroundColor || '',
    bgImg: cs.backgroundImage || '',
    r: [cs.borderTopLeftRadius, cs.borderTopRightRadius, cs.borderBottomRightRadius, cs.borderBottomLeftRadius],
    bw: [cs.borderTopWidth, cs.borderRightWidth, cs.borderBottomWidth, cs.borderLeftWidth],
    bc: [cs.borderTopColor, cs.borderRightColor, cs.borderBottomColor, cs.borderLeftColor],
    bs: [cs.borderTopStyle, cs.borderRightStyle, cs.borderBottomStyle, cs.borderLeftStyle],
    shadow: cs.boxShadow || '',
    opacity: cs.opacity || '1',
  });
  return createHash('sha256').update(payload).digest('hex');
}

function inferDirection(node, kind) {
  const explicit = normalizeDirection(node?.data?.direction);
  if (explicit) {
    return explicit;
  }
  if (!CONTAINER_KINDS.has(kind)) {
    return 'Column';
  }
  const cs = node?.computed || {};
  const display = (cs.display || '').toLowerCase();
  if (display === 'grid' || display === 'inline-grid') {
    return 'Grid';
  }
  if (display === 'flex' || display === 'inline-flex') {
    const wrap = (cs.flexWrap || '').toLowerCase();
    if (wrap === 'wrap' || wrap === 'wrap-reverse') {
      return 'Grid';
    }
    const fd = (cs.flexDirection || 'row').toLowerCase();
    if (fd.startsWith('row')) {
      return 'Row';
    }
    return 'Column';
  }
  const children = Array.isArray(node?.children) ? node.children : [];
  if (
    children.length > 0 &&
    children.every((c) => c?.computed?.position === 'absolute' || c?.computed?.position === 'fixed' || c?.data?.anchor)
  ) {
    return 'Overlay';
  }
  return 'Column';
}

function mapAlignItems(raw) {
  const v = (raw || '').trim().toLowerCase();
  if (v === 'center') {
    return 'Center';
  }
  if (v === 'flex-end' || v === 'end' || v === 'self-end' || v === 'right') {
    return 'End';
  }
  if (v === 'stretch' || v === 'normal' || v === '') {
    return 'Stretch';
  }
  return 'Start';
}

function mapJustifyContent(raw, warnings, nodeId) {
  const v = (raw || '').trim().toLowerCase();
  if (v === 'center') {
    return 'Center';
  }
  if (v === 'flex-end' || v === 'end' || v === 'right') {
    return 'End';
  }
  if (v === 'space-between') {
    return 'SpaceBetween';
  }
  if (v === 'space-around' || v === 'space-evenly') {
    warnings.push(
      `Node '${nodeId}': CSS justify-content '${v}' approximated as Bring Engine 'SpaceBetween'.`
    );
    return 'SpaceBetween';
  }
  return 'Start';
}

function resolveAxisUiSize(axis, node, kind, parentDir, parentInnerExtent, isAnchored, isRootFullViewport) {
  const data = node?.data || {};
  const explicitRaw = axis === 'x' ? data.width : data.height;
  const explicit = parseExplicitUiSize(explicitRaw);
  if (explicit) {
    return explicit;
  }

  if (isRootFullViewport) {
    return { mode: 'Percent', value: 1 };
  }

  const cs = node?.computed || {};
  const authored = node?.authored || {};
  const rectExtent = roundN(Math.max(0, axis === 'x' ? Number(node?.rect?.width) || 0 : Number(node?.rect?.height) || 0), 2);
  const rawAuthored = axis === 'x' ? authored.width : authored.height;
  const flexGrow = parseOptionalFloat(cs.flexGrow) ?? 0;

  // Main-axis flex-grow -> Grow
  const isMainAxis = (axis === 'x' && parentDir === 'Row') || (axis === 'y' && parentDir === 'Column');
  if (!isAnchored && isMainAxis && flexGrow > 0) {
    return { mode: 'Grow', value: roundN(flexGrow, 4) };
  }

  // Explicit percentage authored CSS
  if (rawAuthored && rawAuthored.endsWith('%')) {
    const pct = parseFloat(rawAuthored.slice(0, -1));
    if (Number.isFinite(pct) && pct > 0) {
      return { mode: 'Percent', value: roundN(clamp01(pct / 100), 4) };
    }
  }

  // Explicit auto / fit-content authored CSS
  if (rawAuthored === 'fit-content' || rawAuthored === 'max-content') {
    return { mode: 'Fit', value: 0 };
  }

  // Images MUST keep exact CSS pixel dimensions (2x baked PNGs would render 2x too large under Fit!).
  if (kind === 'Image') {
    return { mode: 'Fixed', value: rectExtent };
  }

  // Explicit pixel/numeric authored dimension
  if (rawAuthored && rawAuthored !== 'auto' && /^[\d.]+px$/i.test(rawAuthored)) {
    return { mode: 'Fixed', value: rectExtent };
  }

  if (kind === 'Label') {
    if (axis === 'x') {
      const ws = (cs.whiteSpace || 'normal').toLowerCase();
      const wrapExplicit = parseOptionalBool(data.wrap);
      const wantsWrap = wrapExplicit === true || (wrapExplicit !== false && ws !== 'nowrap' && ws !== 'pre');
      if (wantsWrap && parentInnerExtent > 0 && rectExtent >= parentInnerExtent - 2 && rawAuthored && rawAuthored !== 'auto') {
        return { mode: 'Percent', value: 1 };
      }
      if (wantsWrap && rawAuthored && rawAuthored !== 'auto') {
        return { mode: 'Fixed', value: rectExtent };
      }
    }
    return { mode: 'Fit', value: 0 };
  }

  // Interactive widgets (Button, Toggle, Slider, ProgressBar, TextInput) usually have explicit dimensions
  if (kind === 'Slider' || kind === 'ProgressBar' || kind === 'TextInput' || kind === 'Button' || kind === 'Toggle') {
    if (axis === 'x' && !isAnchored && parentDir === 'Column' && parentInnerExtent > 0 && Math.abs(rectExtent - parentInnerExtent) <= 1.5 && (!rawAuthored || rawAuthored === 'auto')) {
      return { mode: 'Percent', value: 1 };
    }
    return { mode: 'Fixed', value: rectExtent };
  }

  if (kind === 'ScrollArea') {
    return { mode: 'Fixed', value: rectExtent };
  }

  // Container heuristics
  if (rawAuthored === 'auto' || !rawAuthored) {
    if (axis === 'x' && !isAnchored && parentDir === 'Column' && parentInnerExtent > 0 && Math.abs(rectExtent - parentInnerExtent) <= 1.5) {
      return { mode: 'Percent', value: 1 };
    }
    if (isAnchored && rectExtent > 0) {
      return { mode: 'Fixed', value: rectExtent };
    }
    return { mode: 'Fit', value: 0 };
  }

  return { mode: 'Fixed', value: rectExtent };
}

function checkUnsupportedCssWarnings(node, nodeId, warnings) {
  const cs = node?.computed || {};
  if (cs.backdropFilter && cs.backdropFilter !== 'none') {
    warnings.push(`Node '${nodeId}': CSS backdrop-filter ('${cs.backdropFilter}') is not supported natively in Bring UI and will be ignored.`);
  }
  if (cs.clipPath && cs.clipPath !== 'none') {
    warnings.push(`Node '${nodeId}': CSS clip-path ('${cs.clipPath}') is not natively supported in Bring UI containers.`);
  }
  if (cs.transform && cs.transform !== 'none') {
    const m2d = cs.transform.match(/^matrix\(\s*([^,]+),\s*([^,]+),\s*([^,]+),\s*([^,]+),\s*([^,]+),\s*([^)]+)\)$/);
    if (m2d) {
      const [a, b, c, d] = [Number(m2d[1]), Number(m2d[2]), Number(m2d[3]), Number(m2d[4])];
      const isPureTranslation =
        Math.abs(a - 1) < 1e-3 && Math.abs(b) < 1e-3 && Math.abs(c) < 1e-3 && Math.abs(d - 1) < 1e-3;
      if (!isPureTranslation) {
        warnings.push(
          `Node '${nodeId}': CSS transform ('${cs.transform}') includes rotation/scale/skew which is not supported on Bring UI layout rects.`
        );
      }
    } else if (cs.transform.startsWith('matrix3d(') || /rotate|skew|scale/i.test(cs.transform)) {
      warnings.push(
        `Node '${nodeId}': CSS transform ('${cs.transform}') is not supported on Bring UI layout rects.`
      );
    }
  }
  const fd = (cs.flexDirection || '').toLowerCase();
  if (fd === 'row-reverse' || fd === 'column-reverse') {
    warnings.push(`Node '${nodeId}': CSS flex-direction '${fd}' mapped as non-reversed '${fd.startsWith('row') ? 'Row' : 'Column'}'.`);
  }
}

/**
 * Computes the deterministic list of DOM nodes that require PNG chrome/graphic baking.
 */
export function planBakeTargets(snapshot, options = {}) {
  const renderMode = options.renderMode || 'auto';
  const bakeScale = Number.isFinite(options.bakeScale) && options.bakeScale > 0 ? options.bakeScale : 2;
  const targets = [];
  const usedIds = new Set();

  function walk(node) {
    if (!node) {
      return;
    }
    const kind = inferNodeKind(node);
    const idCandidate = node?.data?.id || node?.id || `${kind.toLowerCase()}_${node?.extractIndex ?? targets.length}`;
    const nodeId = makeUniqueId(idCandidate, usedIds);
    const strategy = resolveNodeRenderStrategy(node, kind, renderMode);

    if (strategy.needsBake && Number(node?.rect?.width) > 0 && Number(node?.rect?.height) > 0) {
      const pixelWidth = Math.max(1, Math.round(Number(node.rect.width) * bakeScale));
      const pixelHeight = Math.max(1, Math.round(Number(node.rect.height) * bakeScale));
      const sliceBorders = computeNineSliceBorders(node, { bakeScale, pixelWidth, pixelHeight, kind });
      targets.push({
        extractIndex: node.extractIndex,
        nodeId,
        slug: sanitizeSlug(node?.data?.id || node?.id || kind.toLowerCase(), 'ui'),
        kind,
        isGraphic: Boolean(node.isSvg || node.isImg || kind === 'Image'),
        rect: node.rect,
        pixelWidth,
        pixelHeight,
        sliceBorders,
      });
    }

    if (CONTAINER_KINDS.has(kind) && Array.isArray(node.children)) {
      for (const child of node.children) {
        walk(child);
      }
    }
  }

  walk(snapshot?.root);
  return targets;
}

/**
 * Compiles an extracted DOM snapshot (+ optional live `bakedAssets` map) into a canonical
 * Bring Engine `.ui.json` object, deduplicated `packSprites` list, warnings, and validation errors.
 */
export function compileDomToBring(snapshot, options = {}) {
  if (!snapshot || !snapshot.root) {
    throw new Error('DOM snapshot must contain a root node.');
  }

  const renderMode = options.renderMode || 'auto';
  const bakeScale = Number.isFinite(options.bakeScale) && options.bakeScale > 0 ? options.bakeScale : 2;
  const fontBasePx = Number.isFinite(options.fontBasePx) && options.fontBasePx > 0 ? options.fontBasePx : 48;
  const bakedAssets = options.bakedAssets instanceof Map ? options.bakedAssets : new Map();

  const refW = roundN(
    Number(options.referenceWidth) || Number(snapshot?.viewport?.width) || Number(snapshot?.root?.rect?.width) || 1920,
    2
  );
  const refH = roundN(
    Number(options.referenceHeight) || Number(snapshot?.viewport?.height) || Number(snapshot?.root?.rect?.height) || 1080,
    2
  );

  const scaleMode =
    normalizeScaleMode(options.scaleMode) ||
    normalizeScaleMode(snapshot.scaleMode) ||
    normalizeScaleMode(snapshot?.root?.data?.scaleMode) ||
    'Expand';

  const rawScaleMatch =
    parseOptionalFloat(options.scaleMatch) ??
    parseOptionalFloat(snapshot.scaleMatch) ??
    parseOptionalFloat(snapshot?.root?.data?.scaleMatch) ??
    1;
  const scaleMatch = roundN(clamp01(rawScaleMatch), 4);

  const layoutName = truncateUtf8(options.name || snapshot.name || snapshot?.root?.data?.name || 'UI Layout', 60);

  const nodes = [];
  const usedIds = new Set();
  const warnings = [];
  const packSpriteMap = new Map(); // normalized path -> sprite entry
  const offlineHashToRegion = new Map(); // offline hash -> { atlasRegion, relPath }

  let bakedNodeCount = 0;
  let shaderNodeCount = 0;
  let solidNodeCount = 0;

  const viewportInnerRect = { x: 0, y: 0, width: refW, height: refH };

  function registerPackSprite(relPath, regionName, sliceBorders) {
    const normPath = normalizePackRelPath(relPath);
    if (!normPath) {
      return;
    }
    const key = normPath.toLowerCase();
    const hasSlice = Array.isArray(sliceBorders) && sliceBorders.some((v) => v > 0);
    if (!packSpriteMap.has(key)) {
      const entry = {
        path: normPath,
        name: regionName,
      };
      if (hasSlice) {
        entry.slice = sliceBorders.slice(0, 4);
      }
      entry.pivot = [0.5, 0.5];
      packSpriteMap.set(key, entry);
    }
  }

  function visit(domNode, parentIndex, parentInnerRect, parentDirection) {
    const kind = inferNodeKind(domNode);
    const data = domNode.data || {};
    const cs = domNode.computed || {};
    const authored = domNode.authored || {};
    const rect = domNode.rect || { x: 0, y: 0, width: 0, height: 0 };

    const idCandidate =
      data.id ||
      domNode.id ||
      `${kind.toLowerCase()}_${nodes.length}`;
    const nodeId = makeUniqueId(idCandidate, usedIds);
    const nodeName = truncateUtf8(data.name || domNode.id || nodeId, 60);

    checkUnsupportedCssWarnings(domNode, nodeId, warnings);

    const domTag = (domNode.tag || '').toLowerCase();
    const domRole = (domNode.role || '').toLowerCase();
    if (!data.kind && (domTag === 'button' || domRole === 'button') && Array.isArray(domNode.children) && domNode.children.length > 0) {
      warnings.push(
        `Node '${nodeId}': <button> with nested child elements (e.g. <svg>/<img>) mapped to 'Container' to preserve children; Bring Engine 'Button' widgets are text-only leaves.`
      );
    }

    const isRoot = parentIndex === -1;
    const isRootFullViewport =
      isRoot &&
      Math.abs((rect.x || 0)) <= 1.5 &&
      Math.abs((rect.y || 0)) <= 1.5 &&
      Math.abs((rect.width || 0) - refW) <= 1.5 &&
      Math.abs((rect.height || 0) - refH) <= 1.5;

    const direction = inferDirection(domNode, kind);

    // Padding = CSS padding + border width so inner children/text align with CSS content box.
    const bwL = cs.borderLeftStyle !== 'none' ? parsePx(cs.borderLeftWidth) : 0;
    const bwR = cs.borderRightStyle !== 'none' ? parsePx(cs.borderRightWidth) : 0;
    const bwT = cs.borderTopStyle !== 'none' ? parsePx(cs.borderTopWidth) : 0;
    const bwB = cs.borderBottomStyle !== 'none' ? parsePx(cs.borderBottomWidth) : 0;

    const padLeft = roundN(Math.max(0, parsePx(cs.paddingLeft) + bwL), 2);
    const padBottom = roundN(Math.max(0, parsePx(cs.paddingBottom) + bwB), 2);
    const padRight = roundN(Math.max(0, parsePx(cs.paddingRight) + bwR), 2);
    const padTop = roundN(Math.max(0, parsePx(cs.paddingTop) + bwT), 2);

    // Anchor determination
    const explicitAnchor = normalizeAnchorName(data.anchor);
    const cssPos = (cs.position || 'static').toLowerCase();
    const isPositioned = cssPos === 'absolute' || cssPos === 'fixed';
    const shouldAnchor =
      (explicitAnchor && explicitAnchor !== 'None') ||
      isPositioned ||
      (isRoot && !isRootFullViewport) ||
      (!isRoot && parentDirection === 'Overlay' && !(Math.abs(rect.width - parentInnerRect.width) <= 1.5 && Math.abs(rect.height - parentInnerRect.height) <= 1.5));

    let anchor = 'None';
    let anchorOffset = [0, 0];
    if (shouldAnchor) {
      const resolved = computeAnchorAndOffset(rect, parentInnerRect, explicitAnchor, authored);
      anchor = resolved.anchor;
      anchorOffset = resolved.anchorOffset;
    }

    const widthSize = resolveAxisUiSize(
      'x',
      domNode,
      kind,
      parentDirection,
      parentInnerRect.width,
      anchor !== 'None',
      isRootFullViewport
    );
    const heightSize = resolveAxisUiSize(
      'y',
      domNode,
      kind,
      parentDirection,
      parentInnerRect.height,
      anchor !== 'None',
      isRootFullViewport
    );

    // Gap / CrossGap
    const colGap = parsePx(cs.columnGap) || parsePx(cs.gap);
    const rowGap = parsePx(cs.rowGap) || parsePx(cs.gap);
    let gap = 0;
    let crossGap = 0;
    if (direction === 'Row') {
      gap = roundN(Math.max(0, colGap), 2);
    } else if (direction === 'Column') {
      gap = roundN(Math.max(0, rowGap), 2);
    } else if (direction === 'Grid') {
      gap = roundN(Math.max(0, colGap), 2);
      crossGap = roundN(Math.max(0, rowGap), 2);
    }

    const alignItems = mapAlignItems(cs.alignItems);
    const justifyContent = mapJustifyContent(cs.justifyContent, warnings, nodeId);

    // Render strategy (bake vs shader vs solid)
    const strategy = resolveNodeRenderStrategy(domNode, kind, renderMode);
    const opacity = parseOptionalFloat(cs.opacity) ?? 1;

    let atlasRegion = '';
    let sliceScale = 1;
    let backgroundColor = strategy.baseColor;

    if (strategy.needsBake) {
      bakedNodeCount++;
      const baked =
        bakedAssets.get(domNode.extractIndex) ||
        bakedAssets.get(nodeId) ||
        null;

      if (baked) {
        atlasRegion = baked.atlasRegion;
        const borders = computeNineSliceBorders(domNode, {
          bakeScale,
          pixelWidth: baked.pixelWidth,
          pixelHeight: baked.pixelHeight,
          kind,
        });
        sliceScale = roundN(1 / bakeScale, 4);
        registerPackSprite(baked.relPath || `${atlasRegion}.png`, atlasRegion, borders);
      } else {
        // Offline deterministic mode (no live Chromium buffer): deduplicate by style hash
        const hash = computeOfflineChromeHash(domNode, kind, bakeScale);
        let regionInfo = offlineHashToRegion.get(hash);
        if (!regionInfo) {
          const slug = sanitizeSlug(data.id || domNode.id || kind.toLowerCase(), 'ui');
          const shortHash = hash.slice(0, 8);
          const regionName = `ui/${slug}_${shortHash}`;
          regionInfo = { atlasRegion: regionName, relPath: `${regionName}.png` };
          offlineHashToRegion.set(hash, regionInfo);
        }
        atlasRegion = regionInfo.atlasRegion;
        const pixelW = Math.max(1, Math.round((Number(rect.width) || 1) * bakeScale));
        const pixelH = Math.max(1, Math.round((Number(rect.height) || 1) * bakeScale));
        const borders = computeNineSliceBorders(domNode, {
          bakeScale,
          pixelWidth: pixelW,
          pixelHeight: pixelH,
          kind,
        });
        sliceScale = roundN(1 / bakeScale, 4);
        registerPackSprite(regionInfo.relPath, atlasRegion, borders);
      }

      // Baked PNG already contains exact colors & opacity -> untinted white so Bring doesn't double-multiply!
      backgroundColor = [1, 1, 1, 1];
    } else if (data.atlasRegion) {
      // Hand-authored atlas region: bind directly without mutating pack.json or forcing baked sliceScale!
      atlasRegion = normalizePackRelPath(data.atlasRegion);
      sliceScale = 1;
      backgroundColor = [1, 1, 1, roundN(clamp01(opacity))];
    }

    if (strategy.shader) {
      shaderNodeCount++;
    } else if (!strategy.needsBake && !atlasRegion && backgroundColor[3] > 0.002) {
      solidNodeCount++;
    }

    // Interactive state colors (Hover / Pressed)
    const isInteractiveBg = kind === 'Button' || kind === 'Toggle';
    let hoverColor = [0, 0, 0, 0];
    let pressedColor = [0, 0, 0, 0];
    if (data.hoverColor) {
      hoverColor = parseCssColor(data.hoverColor);
    } else if (isInteractiveBg && authored.hoverBackgroundColor && !atlasRegion) {
      hoverColor = parseCssColor(authored.hoverBackgroundColor, opacity);
    } else if (isInteractiveBg) {
      hoverColor = atlasRegion ? [0.94, 0.97, 1, 1] : adjustColorBrightness(backgroundColor, 0.12);
    }

    if (data.pressedColor) {
      pressedColor = parseCssColor(data.pressedColor);
    } else if (isInteractiveBg && authored.activeBackgroundColor && !atlasRegion) {
      pressedColor = parseCssColor(authored.activeBackgroundColor, opacity);
    } else if (isInteractiveBg) {
      pressedColor = atlasRegion ? [0.8, 0.84, 0.9, 1] : adjustColorBrightness(backgroundColor, -0.14);
    }

    // Accent & focus colors
    let accentColor = DEFAULT_ACCENT_COLOR.slice();
    if (data.accentColor) {
      accentColor = parseCssColor(data.accentColor);
    } else if (domNode.innerAccentColor) {
      const innerGrad = parseCssLinearGradient(domNode.innerAccentColor);
      accentColor = innerGrad ? innerGrad.stops[0].color : parseCssColor(domNode.innerAccentColor);
    } else if (cs.accentColor && cs.accentColor !== 'auto') {
      const parsed = parseCssColor(cs.accentColor);
      if (parsed[3] > 0.002) {
        accentColor = parsed;
      }
    }

    let focusedBorderColor = DEFAULT_FOCUSED_BORDER_COLOR.slice();
    if (data.focusColor) {
      focusedBorderColor = parseCssColor(data.focusColor);
    } else if (cs.outlineStyle && cs.outlineStyle !== 'none' && cs.outlineColor) {
      const parsed = parseCssColor(cs.outlineColor);
      if (parsed[3] > 0.002) {
        focusedBorderColor = parsed;
      }
    }

    const textColor = cs.color ? parseCssColor(cs.color, opacity) : [1, 1, 1, 1];

    // Typography calibration
    const fontSizePx = parsePx(cs.fontSize) || 18;
    const fontScale = roundN(clamp(fontSizePx / fontBasePx, 0.05, 8), 4);
    let lineSpacing = 1.15;
    if (cs.lineHeight && cs.lineHeight !== 'normal') {
      const lhPx = parsePx(cs.lineHeight);
      if (lhPx > 0 && fontSizePx > 0) {
        lineSpacing = roundN(clamp(lhPx / fontSizePx, 0.8, 3), 4);
      }
    }

    let textAlignH = 'Left';
    const cssTextAlign = (cs.textAlign || '').toLowerCase();
    if (cssTextAlign === 'center') {
      textAlignH = 'Center';
    } else if (cssTextAlign === 'right' || cssTextAlign === 'end') {
      textAlignH = 'Right';
    } else if (kind === 'Button' && ((cs.display || '').includes('flex') ? cs.justifyContent === 'center' : true)) {
      textAlignH = 'Center';
    }

    let textAlignV = 'Middle';
    if (kind === 'Label') {
      if ((cs.display || '').includes('flex') && cs.alignItems === 'center') {
        textAlignV = 'Middle';
      } else if ((cs.display || '').includes('flex') && (cs.alignItems === 'flex-end' || cs.alignItems === 'end')) {
        textAlignV = 'Bottom';
      } else {
        textAlignV = 'Top';
      }
    } else if (kind === 'Button' || kind === 'Toggle' || kind === 'TextInput') {
      textAlignV = 'Middle';
    }

    const explicitWrap = parseOptionalBool(data.wrap);
    const whiteSpace = (cs.whiteSpace || 'normal').toLowerCase();
    const wrapText =
      explicitWrap !== null
        ? explicitWrap
        : kind === 'Label' && whiteSpace !== 'nowrap' && whiteSpace !== 'pre' && widthSize.mode !== 'Fit';

    const richTextEnabled = parseOptionalBool(data.richText) ?? false;

    const overflowClip =
      kind === 'ScrollArea' ||
      cs.overflow === 'hidden' ||
      cs.overflow === 'clip' ||
      cs.overflowX === 'hidden' ||
      cs.overflowY === 'hidden';
    const clipChildren = CONTAINER_KINDS.has(kind) && overflowClip;

    const explicitBlockPointer = parseOptionalBool(data.blockPointer);
    const pointerNone = (cs.pointerEvents || '').toLowerCase() === 'none';
    const blockPointer =
      explicitBlockPointer !== null
        ? explicitBlockPointer
        : !pointerNone &&
          (kind === 'Button' ||
            kind === 'Toggle' ||
            kind === 'Slider' ||
            kind === 'TextInput' ||
            kind === 'ScrollArea' ||
            (kind === 'Container' && (Boolean(atlasRegion) || backgroundColor[3] > 0.002)));

    const explicitVisible = parseOptionalBool(data.visible);
    const visible =
      explicitVisible !== null
        ? explicitVisible
        : cs.display !== 'none' && cs.visibility !== 'hidden';

    const disabled = Boolean(domNode.disabled) || parseOptionalBool(data.disabled) === true;

    // Widget value defaults
    const minVal = parseOptionalFloat(data.min) ?? parseOptionalFloat(domNode.min) ?? 0;
    const maxVal = parseOptionalFloat(data.max) ?? parseOptionalFloat(domNode.max) ?? 1;
    const defaultFloat =
      parseOptionalFloat(data.value) ??
      parseOptionalFloat(domNode.value) ??
      (kind === 'ProgressBar' ? 0.5 : minVal);
    const defaultBool = parseOptionalBool(data.checked) ?? Boolean(domNode.checked);

    const text =
      kind === 'Label' || kind === 'Button' || kind === 'Toggle' || kind === 'TextInput'
        ? truncateUtf8(domNode.text || '', 252)
        : '';

    const style = {
      direction,
      width: widthSize,
      height: heightSize,
      padding: {
        left: padLeft,
        bottom: padBottom,
        right: padRight,
        top: padTop,
      },
      gap,
      crossGap,
      alignItems,
      justifyContent,
      anchor,
      anchorOffset,
      sliceScale,
      backgroundColor,
      hoverColor,
      pressedColor,
      focusedBorderColor,
      accentColor,
      textColor,
      disabledColor: DEFAULT_DISABLED_COLOR.slice(),
      fontScale,
      lineSpacing,
      textAlignH,
      textAlignV,
      richTextEnabled,
      wrapText,
      clipChildren,
      blockPointer,
      disabled,
    };

    if (strategy.shaderParams) {
      style.shaderParams = strategy.shaderParams;
    }
    if (strategy.blendMode) {
      style.blendMode = strategy.blendMode;
    }

    const outNode = {
      id: nodeId,
      name: nodeName,
      parentIndex,
      kind,
      visible,
      text,
      atlasRegion: truncateUtf8(atlasRegion, 252),
      font: truncateUtf8(data.font || '', 252),
      min: roundN(minVal, 4),
      max: roundN(maxVal, 4),
      defaultFloat: roundN(defaultFloat, 4),
      defaultBool,
    };

    if (strategy.shader) {
      outNode.shader = truncateUtf8(strategy.shader, 252);
    }
    if (data.textShader) {
      outNode.textShader = truncateUtf8(data.textShader, 252);
    }
    outNode.style = style;

    const myIndex = nodes.length;
    nodes.push(outNode);

    if (CONTAINER_KINDS.has(kind) && Array.isArray(domNode.children)) {
      const myInnerRect = {
        x: (rect.x || 0) + padLeft,
        y: (rect.y || 0) + padTop,
        width: Math.max(0, (rect.width || 0) - padLeft - padRight),
        height: Math.max(0, (rect.height || 0) - padTop - padBottom),
      };
      for (const child of domNode.children) {
        visit(child, myIndex, myInnerRect, direction);
      }
    }
  }

  visit(snapshot.root, -1, viewportInnerRect, 'Overlay');

  const uiJson = {
    schemaVersion: 1,
    name: layoutName,
    referenceWidth: refW,
    referenceHeight: refH,
    scaleMode,
    scaleMatch,
    nodes,
  };

  const validation = validateUiJson(uiJson);
  const packSprites = Array.from(packSpriteMap.values());

  return {
    uiJson,
    packSprites,
    warnings,
    errors: validation.errors,
    stats: {
      nodeCount: nodes.length,
      bakedNodeCount,
      uniqueBakedSpriteCount: packSprites.length,
      shaderNodeCount,
      solidNodeCount,
    },
  };
}

/**
 * Non-destructively merges generated UI sprite entries into an existing `pack.json` manifest.
 * Preserves all unrelated manifest settings, fonts, and hand-authored sprite entries.
 */
export function mergePackManifest(existingManifest, generatedSprites = [], options = {}) {
  const base =
    existingManifest && typeof existingManifest === 'object' && !Array.isArray(existingManifest)
      ? structuredClone(existingManifest)
      : {
          compression: options.compression || 'brotli',
          atlas_compression: options.atlasCompression || 'auto',
          gltf_texture_compression: options.gltfTextureCompression || 'auto',
          max_atlas_size: options.maxAtlasSize || 2048,
          atlas_padding: options.atlasPadding ?? 2,
          sprites: [],
        };

  if (!Array.isArray(base.sprites)) {
    base.sprites = [];
  }

  function isUnsafePackPath(rawVal, normVal) {
    if (!normVal) {
      return true;
    }
    const rawStr = String(rawVal || '').trim();
    if (/^[/\\]/.test(rawStr) || /^[a-zA-Z]:/.test(rawStr) || rawStr.includes('\0')) {
      return true;
    }
    if (/^[a-zA-Z]:/.test(normVal) || normVal.includes('\0')) {
      return true;
    }
    const segs = normVal.split('/');
    return segs.includes('..') || segs.includes('');
  }

  // Deduplicate incoming generated sprites by normalized path (case-insensitive)
  const dedupGenerated = [];
  const seenPaths = new Set();
  for (const sp of generatedSprites) {
    if (!sp || !sp.path) {
      continue;
    }
    const normPath = normalizePackRelPath(sp.path);
    if (isUnsafePackPath(sp.path, normPath)) {
      throw new Error(`Unsafe sprite path rejected for pack.json: '${sp.path}'.`);
    }
    const rawName = sp.name ? String(sp.name) : normPath.replace(/\.[^.]+$/, '');
    const normName = normalizePackRelPath(rawName);
    if (isUnsafePackPath(rawName, normName)) {
      throw new Error(`Unsafe sprite name rejected for pack.json: '${sp.name}'.`);
    }
    const key = normPath.toLowerCase();
    if (seenPaths.has(key)) {
      continue;
    }
    seenPaths.add(key);
    const cleaned = {
      path: normPath,
      name: normName,
    };
    if (Array.isArray(sp.slice) && sp.slice.length === 4 && sp.slice.some((v) => v > 0)) {
      cleaned.slice = sp.slice.map((v) => Math.max(0, Math.round(Number(v) || 0)));
    }
    if (Array.isArray(sp.pivot) && sp.pivot.length === 2) {
      cleaned.pivot = [roundN(clamp01(sp.pivot[0]), 4), roundN(clamp01(sp.pivot[1]), 4)];
    } else {
      cleaned.pivot = [0.5, 0.5];
    }
    dedupGenerated.push(cleaned);
  }

  // Merge non-destructively into existing sprites array
  for (const gen of dedupGenerated) {
    const genPathKey = gen.path.toLowerCase();
    const genNameKey = gen.name.toLowerCase();
    const existingIdx = base.sprites.findIndex((item) => {
      if (!item || typeof item !== 'object') {
        return false;
      }
      const pKey = normalizePackRelPath(item.path || '').toLowerCase();
      const nKey = String(item.name || '').trim().toLowerCase();
      return pKey === genPathKey || (nKey && nKey === genNameKey);
    });

    if (existingIdx >= 0) {
      const merged = { ...base.sprites[existingIdx], path: gen.path, name: gen.name };
      if (gen.slice) {
        merged.slice = gen.slice;
      } else {
        delete merged.slice;
      }
      if (!Array.isArray(merged.pivot)) {
        merged.pivot = gen.pivot;
      }
      base.sprites[existingIdx] = merged;
    } else {
      base.sprites.push(gen);
    }
  }

  return base;
}

/**
 * Validates a compiled `.ui.json` object against Bring Engine's `UiLayoutAsset` + Stage 2 schema rules.
 */
export function validateUiJson(uiJson) {
  const errors = [];
  if (!uiJson || typeof uiJson !== 'object') {
    return { valid: false, errors: ['UI layout root must be an object.'] };
  }

  if (uiJson.schemaVersion !== 1) {
    errors.push(`Unsupported schemaVersion '${uiJson.schemaVersion}' (expected 1).`);
  }
  if (!Number.isFinite(uiJson.referenceWidth) || uiJson.referenceWidth <= 0) {
    errors.push(`Invalid referenceWidth '${uiJson.referenceWidth}'.`);
  }
  if (!Number.isFinite(uiJson.referenceHeight) || uiJson.referenceHeight <= 0) {
    errors.push(`Invalid referenceHeight '${uiJson.referenceHeight}'.`);
  }
  if (uiJson.scaleMode !== undefined && !VALID_SCALE_MODES.has(uiJson.scaleMode)) {
    errors.push(`Invalid scaleMode '${uiJson.scaleMode}'.`);
  }
  if (uiJson.scaleMatch !== undefined && (!Number.isFinite(uiJson.scaleMatch) || uiJson.scaleMatch < 0 || uiJson.scaleMatch > 1)) {
    errors.push(`Invalid scaleMatch '${uiJson.scaleMatch}' (expected [0..1]).`);
  }

  if (!Array.isArray(uiJson.nodes)) {
    errors.push("'nodes' must be an array.");
    return { valid: false, errors };
  }
  if (uiJson.nodes.length > 16384) {
    errors.push(`Node count ${uiJson.nodes.length} exceeds Bring Engine limit (16384).`);
  }

  const seenIds = new Set();
  const isColorValid = (c) =>
    Array.isArray(c) &&
    c.length === 4 &&
    c.every((v) => typeof v === 'number' && Number.isFinite(v) && v >= 0 && v <= 1);

  for (let i = 0; i < uiJson.nodes.length; i++) {
    const n = uiJson.nodes[i];
    if (!n || typeof n !== 'object') {
      errors.push(`Node ${i} must be an object.`);
      continue;
    }
    if (!n.id || typeof n.id !== 'string') {
      errors.push(`Node ${i} missing non-empty string 'id'.`);
    } else {
      if (utf8ByteLength(n.id) > 60) {
        errors.push(`Node ${i} id '${n.id}' exceeds FixedString64 limit (60 UTF-8 bytes).`);
      }
      if (seenIds.has(n.id)) {
        errors.push(`Duplicate node id '${n.id}' at index ${i}.`);
      }
      seenIds.add(n.id);
    }

    if (!VALID_NODE_KINDS.has(n.kind)) {
      errors.push(`Node ${i} ('${n.id}') has invalid kind '${n.kind}'.`);
    }

    if (!Number.isInteger(n.parentIndex) || n.parentIndex < -1 || n.parentIndex >= uiJson.nodes.length || n.parentIndex === i) {
      errors.push(`Node ${i} ('${n.id}') has invalid parentIndex ${n.parentIndex}.`);
    } else if (n.parentIndex >= 0) {
      const parentKind = uiJson.nodes[n.parentIndex]?.kind;
      if (parentKind && !CONTAINER_KINDS.has(parentKind)) {
        errors.push(`Node ${i} ('${n.id}') parent ${n.parentIndex} is leaf kind '${parentKind}' (only Container/ScrollArea can have children).`);
      }
    }

    // Cycle & depth check
    let depth = 0;
    let cursor = n.parentIndex;
    while (cursor !== -1 && cursor >= 0 && cursor < uiJson.nodes.length) {
      depth++;
      if (depth >= 64) {
        errors.push(`Node ${i} ('${n.id}') forms a parent cycle or exceeds max depth 64.`);
        break;
      }
      cursor = uiJson.nodes[cursor]?.parentIndex ?? -1;
    }

    if (n.name !== undefined && utf8ByteLength(n.name) > 60) {
      errors.push(`Node ${i} ('${n.id}') name exceeds FixedString64 limit (60 UTF-8 bytes).`);
    }
    for (const longKey of ['text', 'atlasRegion', 'font', 'shader', 'textShader']) {
      if (n[longKey] !== undefined && utf8ByteLength(n[longKey]) > 252) {
        errors.push(`Node ${i} ('${n.id}') '${longKey}' exceeds FixedString256 limit (252 UTF-8 bytes).`);
      }
    }
    if (!Number.isFinite(n.min) || !Number.isFinite(n.max) || !Number.isFinite(n.defaultFloat)) {
      errors.push(`Node ${i} ('${n.id}') min/max/defaultFloat must be finite numbers.`);
    }

    const st = n.style;
    if (!st || typeof st !== 'object') {
      errors.push(`Node ${i} ('${n.id}') missing 'style' object.`);
      continue;
    }
    if (!VALID_DIRECTIONS.has(st.direction)) {
      errors.push(`Node ${i} invalid style.direction '${st.direction}'.`);
    }
    if (!st.width || !VALID_SIZING_MODES.has(st.width.mode) || !Number.isFinite(st.width.value)) {
      errors.push(`Node ${i} invalid style.width.`);
    }
    if (!st.height || !VALID_SIZING_MODES.has(st.height.mode) || !Number.isFinite(st.height.value)) {
      errors.push(`Node ${i} invalid style.height.`);
    }
    if (
      !st.padding ||
      !Number.isFinite(st.padding.left) ||
      !Number.isFinite(st.padding.bottom) ||
      !Number.isFinite(st.padding.right) ||
      !Number.isFinite(st.padding.top)
    ) {
      errors.push(`Node ${i} invalid style.padding.`);
    }
    if (!Number.isFinite(st.gap) || st.gap < 0 || !Number.isFinite(st.crossGap) || st.crossGap < 0) {
      errors.push(`Node ${i} invalid style.gap or style.crossGap.`);
    }
    if (!VALID_ALIGNS.has(st.alignItems)) {
      errors.push(`Node ${i} invalid style.alignItems '${st.alignItems}'.`);
    }
    if (!VALID_JUSTIFIES.has(st.justifyContent)) {
      errors.push(`Node ${i} invalid style.justifyContent '${st.justifyContent}'.`);
    }
    if (!VALID_ANCHORS.has(st.anchor)) {
      errors.push(`Node ${i} invalid style.anchor '${st.anchor}'.`);
    }
    if (!Array.isArray(st.anchorOffset) || st.anchorOffset.length !== 2 || !st.anchorOffset.every(Number.isFinite)) {
      errors.push(`Node ${i} invalid style.anchorOffset.`);
    }
    if (!Number.isFinite(st.sliceScale) || st.sliceScale <= 0) {
      errors.push(`Node ${i} invalid style.sliceScale '${st.sliceScale}'.`);
    }
    if (!Number.isFinite(st.fontScale) || st.fontScale <= 0) {
      errors.push(`Node ${i} invalid style.fontScale '${st.fontScale}'.`);
    }
    if (!Number.isFinite(st.lineSpacing) || st.lineSpacing <= 0) {
      errors.push(`Node ${i} invalid style.lineSpacing '${st.lineSpacing}'.`);
    }
    if (!VALID_TEXT_ALIGN_H.has(st.textAlignH)) {
      errors.push(`Node ${i} invalid style.textAlignH '${st.textAlignH}'.`);
    }
    if (!VALID_TEXT_ALIGN_V.has(st.textAlignV)) {
      errors.push(`Node ${i} invalid style.textAlignV '${st.textAlignV}'.`);
    }

    for (const colorKey of [
      'backgroundColor',
      'hoverColor',
      'pressedColor',
      'focusedBorderColor',
      'accentColor',
      'textColor',
      'disabledColor',
    ]) {
      if (!isColorValid(st[colorKey])) {
        errors.push(`Node ${i} invalid style.${colorKey}.`);
      }
    }

    if (st.shaderParams !== undefined) {
      if (!Array.isArray(st.shaderParams) || st.shaderParams.length !== 4 || !st.shaderParams.every(Number.isFinite)) {
        errors.push(`Node ${i} invalid style.shaderParams (expected 4 finite numbers).`);
      }
    }
    if (st.blendMode !== undefined && !VALID_BLEND_MODES.has(st.blendMode)) {
      errors.push(`Node ${i} invalid style.blendMode '${st.blendMode}'.`);
    }
  }

  return {
    valid: errors.length === 0,
    errors,
  };
}
