/**
 * Bring Engine — Browser-side DOM & Computed Style Extractor (ESM + Playwright MCP compatible).
 *
 * `extractDomSnapshot` is 100% self-contained (zero outer closure references) so it can be:
 *   1. Passed directly to Playwright `await page.evaluate(extractDomSnapshot, options)`.
 *   2. Serialized via `getMcpEvaluateScript(options)` and pasted into Playwright MCP `browser_evaluate`.
 */

export function extractDomSnapshot(options = {}) {
  const opts = options || {};
  const tagNodes = opts.tagNodes !== false;
  const skipTags = new Set([
    'script',
    'style',
    'link',
    'meta',
    'noscript',
    'template',
    'head',
    'title',
    'br',
    'wbr',
    'source',
    'track',
    'param',
    'defs',
  ]);

  const leafDataKinds = new Set([
    'label',
    'image',
    'button',
    'toggle',
    'slider',
    'progressbar',
    'progress_bar',
    'textinput',
    'text_input',
  ]);

  function numOrNull(v) {
    if (v === null || v === undefined || v === '') {
      return null;
    }
    const n = Number(v);
    return Number.isFinite(n) ? n : null;
  }

  function parsePx(v) {
    if (!v || v === 'none' || v === 'auto' || v === 'normal') {
      return 0;
    }
    const n = parseFloat(v);
    return Number.isFinite(n) ? n : 0;
  }

  function isTransparentColor(c) {
    if (!c) {
      return true;
    }
    const s = String(c).trim().toLowerCase();
    if (s === 'transparent' || s === 'none') {
      return true;
    }
    const m = s.match(/^rgba?\(\s*([\d.]+)\s*[,\s]\s*([\d.]+)\s*[,\s]\s*([\d.]+)(?:\s*[,/]\s*([\d.]+%?))?\s*\)$/);
    if (!m) {
      return false;
    }
    if (m[4] === undefined) {
      return false;
    }
    const a = m[4].endsWith('%') ? parseFloat(m[4]) / 100 : parseFloat(m[4]);
    return !Number.isFinite(a) || a <= 0.002;
  }

  function readDataAttributes(el) {
    const get = (k) => {
      const v = el.getAttribute(`data-ui-${k}`);
      return v !== null ? v.trim() : null;
    };
    return {
      id: get('id'),
      name: get('name'),
      kind: get('kind'),
      direction: get('direction'),
      anchor: get('anchor'),
      render: get('render'),
      slice: get('slice'),
      shader: get('shader'),
      textShader: get('text-shader'),
      shaderParams: get('shader-params'),
      blend: get('blend'),
      font: get('font'),
      width: get('width'),
      height: get('height'),
      min: get('min'),
      max: get('max'),
      value: get('value'),
      checked: get('checked'),
      visible: get('visible'),
      disabled: get('disabled'),
      hoverColor: get('hover-color'),
      pressedColor: get('pressed-color'),
      accentColor: get('accent-color'),
      focusColor: get('focus-color'),
      wrap: get('wrap'),
      richText: get('rich-text'),
      blockPointer: get('block-pointer'),
      scaleMode: get('scale-mode'),
      scaleMatch: get('scale-match'),
      atlasRegion: get('atlas-region'),
    };
  }

  // Pre-collect CSS style rules once for fast authored-property & :hover/:active lookup.
  const collectedRules = [];
  function collectRulesFromList(ruleList) {
    if (!ruleList) {
      return;
    }
    for (let i = 0; i < ruleList.length; i++) {
      const rule = ruleList[i];
      if (rule.type === 1 && rule.selectorText && rule.style) {
        collectedRules.push(rule);
      } else if (rule.cssRules && rule.cssRules.length > 0) {
        if (rule.type === 4 && rule.conditionText) {
          try {
            if (typeof window.matchMedia === 'function' && !window.matchMedia(rule.conditionText).matches) {
              continue;
            }
          } catch {
            // Ignore unparseable media queries
          }
        }
        collectRulesFromList(rule.cssRules);
      }
    }
  }

  try {
    for (let i = 0; i < document.styleSheets.length; i++) {
      try {
        collectRulesFromList(document.styleSheets[i].cssRules);
      } catch {
        // Cross-origin stylesheet — safely ignore
      }
    }
  } catch {
    // Ignore stylesheet inspection errors
  }

  function selectorSpecificity(sel) {
    let ids = 0;
    let classes = 0;
    let tags = 0;
    const cleaned = sel.replace(/:not\(([^)]*)\)/g, ' $1 ');
    const idMatches = cleaned.match(/#[a-zA-Z0-9_-]+/g);
    if (idMatches) {
      ids = idMatches.length;
    }
    const clsMatches = cleaned.match(/(\.[a-zA-Z0-9_-]+|\[[^\]]+\]|:(?!:)[a-zA-Z0-9_-]+)/g);
    if (clsMatches) {
      classes = clsMatches.length;
    }
    const tagMatches = cleaned.match(/(?:^|[\s>+~])([a-zA-Z][a-zA-Z0-9_-]*)/g);
    if (tagMatches) {
      tags = tagMatches.length;
    }
    return ids * 10000 + classes * 100 + tags;
  }

  function readAuthoredHints(el) {
    const props = ['width', 'height', 'left', 'right', 'top', 'bottom', 'transform', 'flex', 'flex-grow'];
    const best = {};
    const bestScore = {};
    let hoverBg = null;
    let hoverScore = -1;
    let activeBg = null;
    let activeScore = -1;

    for (let i = 0; i < collectedRules.length; i++) {
      const rule = collectedRules[i];
      const parts = rule.selectorText.split(',');
      for (let p = 0; p < parts.length; p++) {
        const rawSel = parts[p].trim();
        if (!rawSel) {
          continue;
        }

        // Check :hover / :active pseudo-state background colors
        const hasHover = /:hover\b/.test(rawSel);
        const hasActive = /:active\b/.test(rawSel);
        if (hasHover || hasActive) {
          const baseSel = rawSel.replace(/:(hover|active|focus|focus-visible)\b/g, '').trim();
          if (baseSel) {
            try {
              if (el.matches(baseSel)) {
                const bg = rule.style.getPropertyValue('background-color');
                if (bg) {
                  const score = selectorSpecificity(rawSel) * 100000 + i;
                  if (hasHover && score >= hoverScore) {
                    hoverScore = score;
                    hoverBg = bg.trim();
                  }
                  if (hasActive && score >= activeScore) {
                    activeScore = score;
                    activeBg = bg.trim();
                  }
                }
              }
            } catch {
              // Ignore unsupported selectors
            }
          }
          continue;
        }

        if (/::|:(focus|focus-visible|disabled|visited|placeholder)\b/.test(rawSel)) {
          continue;
        }

        let matched = false;
        try {
          matched = el.matches(rawSel);
        } catch {
          matched = false;
        }
        if (!matched) {
          continue;
        }

        const baseScore = selectorSpecificity(rawSel) * 100000 + i;
        for (let k = 0; k < props.length; k++) {
          const prop = props[k];
          const val = rule.style.getPropertyValue(prop);
          if (!val) {
            continue;
          }
          const imp = rule.style.getPropertyPriority(prop) === 'important' ? 1e12 : 0;
          const score = imp + baseScore;
          if (bestScore[prop] === undefined || score >= bestScore[prop]) {
            bestScore[prop] = score;
            best[prop] = val.trim();
          }
        }
      }
    }

    // Inline styles win over non-important stylesheet rules
    for (let k = 0; k < props.length; k++) {
      const prop = props[k];
      const val = el.style ? el.style.getPropertyValue(prop) : '';
      if (val) {
        best[prop] = val.trim();
      }
    }

    return {
      width: best.width || null,
      height: best.height || null,
      left: best.left || null,
      right: best.right || null,
      top: best.top || null,
      bottom: best.bottom || null,
      transform: best.transform || null,
      flex: best.flex || null,
      flexGrow: best['flex-grow'] || null,
      hoverBackgroundColor: hoverBg,
      activeBackgroundColor: activeBg,
    };
  }

  function readComputed(cs) {
    return {
      display: cs.display,
      flexDirection: cs.flexDirection,
      flexWrap: cs.flexWrap,
      gap: cs.gap,
      rowGap: cs.rowGap,
      columnGap: cs.columnGap,
      paddingTop: cs.paddingTop,
      paddingRight: cs.paddingRight,
      paddingBottom: cs.paddingBottom,
      paddingLeft: cs.paddingLeft,
      alignItems: cs.alignItems,
      justifyContent: cs.justifyContent,
      position: cs.position,
      left: cs.left,
      right: cs.right,
      top: cs.top,
      bottom: cs.bottom,
      width: cs.width,
      height: cs.height,
      minWidth: cs.minWidth,
      minHeight: cs.minHeight,
      flexGrow: cs.flexGrow,
      flexShrink: cs.flexShrink,
      flexBasis: cs.flexBasis,
      overflow: cs.overflow,
      overflowX: cs.overflowX,
      overflowY: cs.overflowY,
      backgroundColor: cs.backgroundColor,
      backgroundImage: cs.backgroundImage,
      borderTopLeftRadius: cs.borderTopLeftRadius,
      borderTopRightRadius: cs.borderTopRightRadius,
      borderBottomRightRadius: cs.borderBottomRightRadius,
      borderBottomLeftRadius: cs.borderBottomLeftRadius,
      borderTopWidth: cs.borderTopWidth,
      borderRightWidth: cs.borderRightWidth,
      borderBottomWidth: cs.borderBottomWidth,
      borderLeftWidth: cs.borderLeftWidth,
      borderTopColor: cs.borderTopColor,
      borderRightColor: cs.borderRightColor,
      borderBottomColor: cs.borderBottomColor,
      borderLeftColor: cs.borderLeftColor,
      borderTopStyle: cs.borderTopStyle,
      borderRightStyle: cs.borderRightStyle,
      borderBottomStyle: cs.borderBottomStyle,
      borderLeftStyle: cs.borderLeftStyle,
      boxShadow: cs.boxShadow,
      color: cs.color,
      accentColor: cs.accentColor,
      outlineColor: cs.outlineColor,
      outlineStyle: cs.outlineStyle,
      fontSize: cs.fontSize,
      fontFamily: cs.fontFamily,
      fontWeight: cs.fontWeight,
      lineHeight: cs.lineHeight,
      textAlign: cs.textAlign,
      whiteSpace: cs.whiteSpace,
      opacity: cs.opacity,
      visibility: cs.visibility,
      pointerEvents: cs.pointerEvents,
      backdropFilter: cs.backdropFilter || cs.webkitBackdropFilter || 'none',
      transform: cs.transform,
      clipPath: cs.clipPath,
    };
  }

  function hasStyledChrome(cs, isSvg, isImg) {
    if (isSvg || isImg) {
      return true;
    }
    const bgImg = cs.backgroundImage;
    if (bgImg && bgImg !== 'none') {
      return true;
    }
    if (cs.boxShadow && cs.boxShadow !== 'none') {
      return true;
    }
    const radii = [
      parsePx(cs.borderTopLeftRadius),
      parsePx(cs.borderTopRightRadius),
      parsePx(cs.borderBottomRightRadius),
      parsePx(cs.borderBottomLeftRadius),
    ];
    const hasRadius = radii.some((r) => r > 0.5);
    const hasBorder =
      (cs.borderTopStyle !== 'none' && parsePx(cs.borderTopWidth) > 0 && !isTransparentColor(cs.borderTopColor)) ||
      (cs.borderRightStyle !== 'none' && parsePx(cs.borderRightWidth) > 0 && !isTransparentColor(cs.borderRightColor)) ||
      (cs.borderBottomStyle !== 'none' && parsePx(cs.borderBottomWidth) > 0 && !isTransparentColor(cs.borderBottomColor)) ||
      (cs.borderLeftStyle !== 'none' && parsePx(cs.borderLeftWidth) > 0 && !isTransparentColor(cs.borderLeftColor));

    if (hasBorder) {
      return true;
    }
    if (hasRadius && !isTransparentColor(cs.backgroundColor)) {
      return true;
    }
    return false;
  }

  function isSemanticLeaf(el, tag, data) {
    if (tag === 'svg' || tag === 'img' || tag === 'canvas' || tag === 'input' || tag === 'textarea' || tag === 'progress') {
      return true;
    }
    if (data.kind && leafDataKinds.has(data.kind.toLowerCase())) {
      return true;
    }
    if (tag === 'button') {
      // If button contains only text/inline spans (no nested interactive widgets or SVG), treat as Bring leaf Button.
      const complexChild = el.querySelector('svg, img, button, input, progress');
      return !complexChild;
    }
    if (tag === 'label') {
      const cb = el.querySelector('input[type="checkbox"]');
      if (cb) {
        return true;
      }
    }
    return false;
  }

  function extractLeafText(el, tag) {
    if (tag === 'input' || tag === 'textarea') {
      return (el.value || el.getAttribute('placeholder') || '').trim();
    }
    return (el.innerText || el.textContent || '').replace(/\s+/g, ' ').trim();
  }

  let nextExtractIndex = 0;

  function selectRootElement() {
    if (opts.rootSelector) {
      const found = document.querySelector(opts.rootSelector);
      if (found) {
        return found;
      }
    }
    const explicit = document.querySelector('[data-ui-root]');
    if (explicit) {
      return explicit;
    }
    if (document.body) {
      const visibleChildren = [];
      for (let i = 0; i < document.body.children.length; i++) {
        const ch = document.body.children[i];
        if (!skipTags.has(ch.tagName.toLowerCase())) {
          visibleChildren.push(ch);
        }
      }
      if (visibleChildren.length === 1) {
        return visibleChildren[0];
      }
      return document.body;
    }
    return document.documentElement;
  }

  function walkElement(el, originX, originY) {
    const tag = el.tagName.toLowerCase();
    if (skipTags.has(tag)) {
      return null;
    }

    const cs = window.getComputedStyle(el);
    const data = readDataAttributes(el);

    if (cs.display === 'none' && !data.id && data.visible !== 'false') {
      return null;
    }

    const rawRect = el.getBoundingClientRect();
    const rect = {
      x: Math.round((rawRect.left - originX) * 100) / 100,
      y: Math.round((rawRect.top - originY) * 100) / 100,
      width: Math.round(rawRect.width * 100) / 100,
      height: Math.round(rawRect.height * 100) / 100,
    };

    const isSvg = tag === 'svg';
    const isImg = tag === 'img' || tag === 'canvas';
    const role = (el.getAttribute('role') || '').trim().toLowerCase();
    const inputType = tag === 'input' ? (el.getAttribute('type') || 'text').trim().toLowerCase() : '';

    const extractIndex = nextExtractIndex++;
    if (tagNodes && typeof el.setAttribute === 'function') {
      el.setAttribute('data-bring-extract-idx', String(extractIndex));
    }

    const computed = readComputed(cs);
    const authored = readAuthoredHints(el);
    const leaf = isSemanticLeaf(el, tag, data);

    let checked = null;
    let value = null;
    let textValue = null;
    let minVal = null;
    let maxVal = null;
    let innerAccentColor = null;

    if (tag === 'input') {
      if (inputType === 'checkbox') {
        checked = Boolean(el.checked);
      } else if (inputType === 'range') {
        minVal = numOrNull(el.min);
        maxVal = numOrNull(el.max);
        value = numOrNull(el.value);
      } else {
        textValue = el.value || el.getAttribute('placeholder') || '';
      }
    } else if (tag === 'textarea') {
      textValue = el.value || el.getAttribute('placeholder') || '';
    } else if (tag === 'progress') {
      minVal = 0;
      maxVal = numOrNull(el.max) ?? 1;
      value = numOrNull(el.value);
    } else if (leaf) {
      const innerInput = el.querySelector('input');
      if (innerInput) {
        const innerType = (innerInput.getAttribute('type') || 'text').toLowerCase();
        if (innerType === 'checkbox') {
          checked = Boolean(innerInput.checked);
        } else if (innerType === 'range') {
          minVal = numOrNull(innerInput.min);
          maxVal = numOrNull(innerInput.max);
          value = numOrNull(innerInput.value);
        } else {
          textValue = innerInput.value || innerInput.getAttribute('placeholder') || '';
        }
      }
      const kindLower = (data.kind || '').toLowerCase();
      if (kindLower === 'progressbar' || kindLower === 'progress_bar' || kindLower === 'slider' || role === 'progressbar' || role === 'slider') {
        const fillEl = el.querySelector('[data-ui-fill], .fill, .bar-fill, .progress-fill, .slider-fill');
        if (fillEl) {
          const fillCs = window.getComputedStyle(fillEl);
          if (!isTransparentColor(fillCs.backgroundColor)) {
            innerAccentColor = fillCs.backgroundColor;
          } else if (fillCs.backgroundImage && fillCs.backgroundImage !== 'none') {
            innerAccentColor = fillCs.backgroundImage;
          }
          if (value === null && data.value === null && rawRect.width > 0) {
            const fillRect = fillEl.getBoundingClientRect();
            const padL = parsePx(cs.paddingLeft) + parsePx(cs.borderLeftWidth);
            const padR = parsePx(cs.paddingRight) + parsePx(cs.borderRightWidth);
            const innerW = Math.max(1, rawRect.width - padL - padR);
            value = Math.max(0, Math.min(1, Math.round((fillRect.width / innerW) * 1000) / 1000));
          }
        }
      }
    }

    const elementChildren = [];
    for (let i = 0; i < el.children.length; i++) {
      const chTag = el.children[i].tagName.toLowerCase();
      if (!skipTags.has(chTag)) {
        elementChildren.push(el.children[i]);
      }
    }

    const children = [];
    let text = '';

    if (leaf || elementChildren.length === 0) {
      if (!isSvg && !isImg) {
        text = textValue !== null ? textValue : extractLeafText(el, tag);
      }
    } else {
      // Container with element children: walk child nodes in DOM order (also preserving direct text nodes).
      for (let i = 0; i < el.childNodes.length; i++) {
        const child = el.childNodes[i];
        if (child.nodeType === 1) {
          const walked = walkElement(child, originX, originY);
          if (walked) {
            children.push(walked);
          }
        } else if (child.nodeType === 3) {
          const rawText = (child.textContent || '').replace(/\s+/g, ' ').trim();
          if (rawText.length > 0) {
            let tRect = rect;
            try {
              const range = document.createRange();
              range.selectNodeContents(child);
              const r = range.getBoundingClientRect();
              if (r.width > 0 || r.height > 0) {
                tRect = {
                  x: Math.round((r.left - originX) * 100) / 100,
                  y: Math.round((r.top - originY) * 100) / 100,
                  width: Math.round(r.width * 100) / 100,
                  height: Math.round(r.height * 100) / 100,
                };
              }
            } catch {
              // Keep parent rect fallback
            }
            children.push({
              extractIndex: -1,
              tag: '#text',
              id: '',
              className: '',
              role: '',
              inputType: '',
              disabled: false,
              checked: null,
              value: null,
              textValue: null,
              min: null,
              max: null,
              text: rawText,
              hasElementChildren: false,
              isSvg: false,
              isImg: false,
              rect: tRect,
              data: {},
              authored: {},
              computed: {
                display: 'inline',
                position: 'static',
                backgroundColor: 'rgba(0, 0, 0, 0)',
                backgroundImage: 'none',
                boxShadow: 'none',
                color: computed.color,
                fontSize: computed.fontSize,
                fontFamily: computed.fontFamily,
                fontWeight: computed.fontWeight,
                lineHeight: computed.lineHeight,
                textAlign: computed.textAlign,
                whiteSpace: computed.whiteSpace,
                opacity: computed.opacity,
                visibility: computed.visibility,
                pointerEvents: 'none',
              },
              innerAccentColor: null,
              needsBakeHint: false,
              children: [],
            });
          }
        }
      }
    }

    const disabled =
      Boolean(el.disabled) ||
      el.getAttribute('aria-disabled') === 'true' ||
      data.disabled === 'true';

    return {
      extractIndex,
      tag,
      id: el.id || '',
      className: typeof el.className === 'string' ? el.className : (el.getAttribute('class') || ''),
      role,
      inputType,
      disabled,
      checked,
      value,
      textValue,
      min: minVal,
      max: maxVal,
      text,
      hasElementChildren: elementChildren.length > 0,
      isSvg,
      isImg,
      rect,
      data,
      authored,
      computed,
      innerAccentColor,
      needsBakeHint: hasStyledChrome(cs, isSvg, isImg),
      children,
    };
  }

  const rootEl = selectRootElement();
  if (!rootEl) {
    throw new Error('Could not locate a root UI element in document.');
  }

  const rootRect = rootEl.getBoundingClientRect();
  const originX = opts.originRelativeToRoot ? rootRect.left : 0;
  const originY = opts.originRelativeToRoot ? rootRect.top : 0;

  const rootNode = walkElement(rootEl, originX, originY);
  const vpWidth =
    numOrNull(opts.width) ||
    Math.round(window.innerWidth || rootRect.width || 1920);
  const vpHeight =
    numOrNull(opts.height) ||
    Math.round(window.innerHeight || rootRect.height || 1080);

  const rootData = rootNode ? rootNode.data || {} : {};
  const layoutName =
    opts.name ||
    rootData.name ||
    (typeof document.title === 'string' && document.title.trim() ? document.title.trim() : '') ||
    'UI Layout';

  return {
    schemaVersion: 1,
    name: layoutName,
    viewport: {
      width: vpWidth,
      height: vpHeight,
    },
    scaleMode: rootData.scaleMode || null,
    scaleMatch: numOrNull(rootData.scaleMatch),
    root: rootNode,
  };
}

/**
 * Returns a self-contained JS expression string ready for Playwright MCP `browser_evaluate`
 * or Chrome DevTools Console (evaluates to the JSON snapshot object).
 */
export function getMcpEvaluateScript(options = {}) {
  return `(${extractDomSnapshot.toString()})(${JSON.stringify(options)})`;
}
