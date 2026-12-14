#!/usr/bin/env node
/**
 * Bring Engine — HTML/CSS Flexbox -> `.ui.json` + 9-Slice `pack.json` Importer CLI.
 *
 * Supports:
 *   - Live Playwright Chromium capture (`--html <file-or-url>`) with 2x HiDPI transparent
 *     chrome baking, SHA-256 sprite deduplication, and reference screenshot export (`--preview-out`).
 *   - Offline / Playwright MCP snapshot compilation (`--dom-json <snapshot.json>`) with zero browser dependency.
 *   - Canonical Bring Engine 3-folder project layout (`--project <gameRoot>`) or explicit `--out` / `--raw-assets`.
 */

import { createHash } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath, pathToFileURL } from 'node:url';

import { extractDomSnapshot } from './extract-dom.js';
import {
  compileDomToBring,
  mergePackManifest,
  planBakeTargets,
  sanitizeSlug,
} from './dom-to-bring.mjs';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);

export function printHelp() {
  console.log(`Bring Engine HTML/CSS UI Importer (bring-ui-import)

Usage:
  node tools/BringUiImport/bring-ui-import.mjs --html <path-or-url> [options]
  node tools/BringUiImport/bring-ui-import.mjs --dom-json <snapshot.json> [options]

Input (choose one):
  --html <path-or-url>        HTML file path or http(s):// URL (captures via Playwright Chromium)
  --dom-json <path>           Pre-extracted extract-dom.js JSON snapshot (offline / Playwright MCP mode)

Output destinations:
  --project <gameRoot>        Game project root (writes assets/ui/<slug>.ui.json and raw_assets/<bundle>/)
  --out <uiJsonPath>          Explicit output path for compiled .ui.json
  --raw-assets <bundleDir>    Explicit output directory for baked ui/*.png and pack.json
  --bundle <name>             Bundle subfolder under raw_assets/ (default: "ui")
  --name <layoutName>         Override layout display name (also used for default filename)
  --preview-out <pngPath>     Save full-viewport HTML reference screenshot (live --html mode)
  --snapshot-out <jsonPath>   Save extracted DOM snapshot JSON (live --html mode)

Layout & Rendering options:
  --width <px>                Reference viewport width in CSS px (default: 1920)
  --height <px>               Reference viewport height in CSS px (default: 1080)
  --bake-scale <num>          HiDPI PNG bake scale factor (default: 2 -> sliceScale = 0.5)
  --render-mode <mode>        auto | bake | shader (default: auto)
  --font-base-px <px>         Bring Engine SDF font base bake pixel size (default: 48)
  --scale-mode <mode>         Expand | MatchWidthOrHeight | Shrink | ConstantPixelSize
  --scale-match <0..1>        MatchWidthOrHeight blend factor (default: 1)

Packing & Execution:
  --pack                      Run BringPacker after writing raw_assets/<bundle>/
  --pack-out <bpackPath>      Explicit output .bpack path when --pack is set
  --dry-run                   Compile & validate without writing any files
  --help, -h                  Show this help message
`);
}

export function parseCliArgs(argv) {
  const args = {
    html: null,
    domJson: null,
    project: null,
    out: null,
    rawAssets: null,
    bundle: 'ui',
    name: null,
    previewOut: null,
    snapshotOut: null,
    width: 1920,
    height: 1080,
    widthExplicit: false,
    heightExplicit: false,
    bakeScale: 2,
    renderMode: 'auto',
    fontBasePx: 48,
    scaleMode: null,
    scaleMatch: null,
    pack: false,
    packOut: null,
    dryRun: false,
    help: false,
  };

  function needValue(i, flag) {
    if (i + 1 >= argv.length) {
      throw new Error(`Missing value for argument '${flag}'.`);
    }
    return argv[i + 1];
  }

  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--help' || a === '-h') {
      args.help = true;
    } else if (a === '--html') {
      args.html = needValue(i++, a);
    } else if (a === '--dom-json') {
      args.domJson = needValue(i++, a);
    } else if (a === '--project') {
      args.project = needValue(i++, a);
    } else if (a === '--out' || a === '-o') {
      args.out = needValue(i++, a);
    } else if (a === '--raw-assets') {
      args.rawAssets = needValue(i++, a);
    } else if (a === '--bundle') {
      args.bundle = needValue(i++, a).trim();
      if (
        !args.bundle ||
        args.bundle === '.' ||
        args.bundle.includes('..') ||
        /[\\/:\0]/.test(args.bundle)
      ) {
        throw new Error(
          `Invalid --bundle '${args.bundle}'. Expected a single folder name without '..', '/', '\\', or ':'.`
        );
      }
    } else if (a === '--name') {
      args.name = needValue(i++, a);
    } else if (a === '--preview-out') {
      args.previewOut = needValue(i++, a);
    } else if (a === '--snapshot-out') {
      args.snapshotOut = needValue(i++, a);
    } else if (a === '--width') {
      args.width = Number(needValue(i++, a));
      args.widthExplicit = true;
      if (!Number.isFinite(args.width) || args.width <= 0) {
        throw new Error(`Invalid --width '${args.width}'. Expected positive number.`);
      }
    } else if (a === '--height') {
      args.height = Number(needValue(i++, a));
      args.heightExplicit = true;
      if (!Number.isFinite(args.height) || args.height <= 0) {
        throw new Error(`Invalid --height '${args.height}'. Expected positive number.`);
      }
    } else if (a === '--bake-scale') {
      args.bakeScale = Number(needValue(i++, a));
      if (!Number.isFinite(args.bakeScale) || args.bakeScale <= 0) {
        throw new Error(`Invalid --bake-scale '${args.bakeScale}'. Expected positive number.`);
      }
    } else if (a === '--render-mode') {
      args.renderMode = needValue(i++, a).toLowerCase();
      if (!['auto', 'bake', 'shader'].includes(args.renderMode)) {
        throw new Error(`Invalid --render-mode '${args.renderMode}'. Expected auto | bake | shader.`);
      }
    } else if (a === '--font-base-px') {
      args.fontBasePx = Number(needValue(i++, a));
      if (!Number.isFinite(args.fontBasePx) || args.fontBasePx <= 0) {
        throw new Error(`Invalid --font-base-px '${args.fontBasePx}'. Expected positive number.`);
      }
    } else if (a === '--scale-mode') {
      args.scaleMode = needValue(i++, a);
    } else if (a === '--scale-match') {
      args.scaleMatch = Number(needValue(i++, a));
      if (!Number.isFinite(args.scaleMatch) || args.scaleMatch < 0 || args.scaleMatch > 1) {
        throw new Error(`Invalid --scale-match '${args.scaleMatch}'. Expected finite number in [0..1].`);
      }
    } else if (a === '--pack') {
      args.pack = true;
    } else if (a === '--pack-out') {
      args.packOut = needValue(i++, a);
    } else if (a === '--dry-run') {
      args.dryRun = true;
    } else {
      throw new Error(`Unknown CLI argument '${a}'. Use --help for usage.`);
    }
  }

  return args;
}

/**
 * Reads exact PNG width & height directly from the 24-byte PNG IHDR header (zero dependencies).
 */
export function readPngDimensions(buffer) {
  if (!Buffer.isBuffer(buffer) || buffer.length < 24) {
    return null;
  }
  // PNG signature: 89 50 4E 47 0D 0A 1A 0A
  if (
    buffer[0] !== 0x89 ||
    buffer[1] !== 0x50 ||
    buffer[2] !== 0x4e ||
    buffer[3] !== 0x47 ||
    buffer[4] !== 0x0d ||
    buffer[5] !== 0x0a ||
    buffer[6] !== 0x1a ||
    buffer[7] !== 0x0a
  ) {
    return null;
  }
  const width = buffer.readUInt32BE(16);
  const height = buffer.readUInt32BE(20);
  if (width <= 0 || height <= 0) {
    return null;
  }
  return { width, height };
}

/**
 * Atomic file write (same-directory `.tmp` + rename) with UTF-8 no-BOM for strings.
 */
export function atomicWriteFile(filePath, content) {
  const fullPath = path.resolve(filePath);
  const dir = path.dirname(fullPath);
  fs.mkdirSync(dir, { recursive: true });
  const tmpPath = `${fullPath}.tmp.${process.pid}.${Date.now()}.${Math.random().toString(16).slice(2, 8)}`;
  try {
    if (Buffer.isBuffer(content)) {
      fs.writeFileSync(tmpPath, content);
    } else {
      fs.writeFileSync(tmpPath, String(content), { encoding: 'utf8' });
    }
    let lastRenameErr = null;
    for (let attempt = 0; attempt < 3; attempt++) {
      try {
        fs.renameSync(tmpPath, fullPath);
        lastRenameErr = null;
        break;
      } catch (err) {
        lastRenameErr = err;
        if (err?.code !== 'EPERM' && err?.code !== 'EBUSY' && err?.code !== 'EACCES') {
          break;
        }
      }
    }
    if (lastRenameErr) {
      throw lastRenameErr;
    }
  } catch (err) {
    try {
      if (fs.existsSync(tmpPath)) {
        fs.unlinkSync(tmpPath);
      }
    } catch {
      // Ignore cleanup failure
    }
    throw err;
  }
}

function readJsonWithoutBom(filePath) {
  let raw = fs.readFileSync(filePath, 'utf8');
  if (raw.charCodeAt(0) === 0xfeff) {
    raw = raw.slice(1);
  }
  return JSON.parse(raw);
}

async function launchChromiumBrowser() {
  let playwrightMod = null;
  const attempts = ['playwright', 'playwright-core'];
  for (const pkg of attempts) {
    try {
      playwrightMod = await import(pkg);
      break;
    } catch {
      // Try next package name
    }
  }

  if (!playwrightMod || !playwrightMod.chromium) {
    throw new Error(
      [
        'Playwright is not installed for live --html capture.',
        'Install it via:',
        '  npm install --prefix tools/BringUiImport playwright',
        '  npx --prefix tools/BringUiImport playwright install chromium',
        'Or use Playwright MCP (`browser_evaluate` with `extract-dom.js`) and run with `--dom-json <snapshot.json>`.',
      ].join('\n')
    );
  }

  const { chromium } = playwrightMod;
  const launchCandidates = [
    { label: 'Playwright bundled Chromium', opts: { headless: true } },
    { label: 'system Microsoft Edge (msedge)', opts: { headless: true, channel: 'msedge' } },
    { label: 'system Google Chrome (chrome)', opts: { headless: true, channel: 'chrome' } },
    { label: 'system Chromium (chromium)', opts: { headless: true, channel: 'chromium' } },
  ];

  const failures = [];
  for (const candidate of launchCandidates) {
    try {
      const browser = await chromium.launch(candidate.opts);
      return { browser, label: candidate.label };
    } catch (err) {
      failures.push(`  - ${candidate.label}: ${err?.message?.split('\n')[0] || err}`);
    }
  }

  throw new Error(
    [
      'Failed to launch any Chromium browser channel:',
      ...failures,
      '',
      'Fix by installing Playwright Chromium:',
      '  npx --prefix tools/BringUiImport playwright install chromium',
      'Or capture a snapshot via Playwright MCP and pass `--dom-json <snapshot.json>`.',
    ].join('\n')
  );
}

async function captureHtmlWithPlaywright(args) {
  const { browser, label } = await launchChromiumBrowser();
  console.log(`[BringUiImport] Browser: ${label}`);

  try {
    const context = await browser.newContext({
      viewport: { width: Math.round(args.width), height: Math.round(args.height) },
      deviceScaleFactor: args.bakeScale,
    });
    const page = await context.newPage();

    const isHttp = /^https?:\/\//i.test(args.html);
    const targetUrl = isHttp ? args.html : pathToFileURL(path.resolve(args.html)).href;
    if (!isHttp && !fs.existsSync(path.resolve(args.html))) {
      throw new Error(`HTML input file not found: '${args.html}'.`);
    }

    await page.goto(targetUrl, { waitUntil: 'networkidle' });
    await page.evaluate(async () => {
      if (document.fonts && document.fonts.ready) {
        await document.fonts.ready;
      }
    });

    if (args.previewOut && !args.dryRun) {
      const previewPath = path.resolve(args.previewOut);
      fs.mkdirSync(path.dirname(previewPath), { recursive: true });
      await page.screenshot({ path: previewPath, animations: 'disabled' });
      console.log(`[BringUiImport] Saved reference preview -> ${previewPath}`);
    }

    const snapshot = await page.evaluate(extractDomSnapshot, {
      width: args.width,
      height: args.height,
      name: args.name || undefined,
      tagNodes: true,
    });

    if (args.snapshotOut && !args.dryRun) {
      atomicWriteFile(args.snapshotOut, `${JSON.stringify(snapshot, null, 2)}\n`);
      console.log(`[BringUiImport] Saved DOM snapshot -> ${path.resolve(args.snapshotOut)}`);
    }

    const bakeTargets = planBakeTargets(snapshot, {
      renderMode: args.renderMode,
      bakeScale: args.bakeScale,
    });

    const bakedAssets = new Map(); // extractIndex -> { atlasRegion, relPath, pixelWidth, pixelHeight, hash }
    const hashToBuffer = new Map(); // sha256 -> { buffer, atlasRegion, relPath, pixelWidth, pixelHeight }

    if (bakeTargets.length > 0) {
      // Inject clean isolation stylesheet once; cleaned up unconditionally in finally.
      await page.evaluate(() => {
        const styleEl = document.createElement('style');
        styleEl.id = '__bring_ui_bake_style';
        styleEl.textContent = `
          html.__bring-baking,
          html.__bring-baking body {
            background: transparent !important;
            background-image: none !important;
          }
          html.__bring-baking * {
            visibility: hidden !important;
            transition: none !important;
            animation: none !important;
          }
          html.__bring-baking [data-bring-bake-target="chrome"] {
            visibility: visible !important;
            appearance: none !important;
            -webkit-appearance: none !important;
            color: transparent !important;
            -webkit-text-fill-color: transparent !important;
            text-shadow: none !important;
            caret-color: transparent !important;
          }
          html.__bring-baking [data-bring-bake-target="chrome"]::placeholder {
            color: transparent !important;
            -webkit-text-fill-color: transparent !important;
          }
          html.__bring-baking [data-bring-bake-target="chrome"] * {
            visibility: hidden !important;
          }
          html.__bring-baking [data-bring-bake-target="graphic"],
          html.__bring-baking [data-bring-bake-target="graphic"] * {
            visibility: visible !important;
          }
        `;
        document.head.appendChild(styleEl);
        document.documentElement.classList.add('__bring-baking');
      });

      try {
        for (const target of bakeTargets) {
          if (target.extractIndex < 0) {
            continue;
          }
          const modeAttr = target.isGraphic ? 'graphic' : 'chrome';
          const marked = await page.evaluate(
            ({ idx, mode }) => {
              const el = document.querySelector(`[data-bring-extract-idx="${idx}"]`);
              if (!el) {
                return false;
              }
              el.setAttribute('data-bring-bake-target', mode);
              return true;
            },
            { idx: target.extractIndex, mode: modeAttr }
          );

          if (!marked) {
            continue;
          }

          try {
            const locator = page.locator(`[data-bring-extract-idx="${target.extractIndex}"]`);
            const pngBuffer = await locator.screenshot({
              omitBackground: true,
              animations: 'disabled',
            });

            const hash = createHash('sha256').update(pngBuffer).digest('hex');
            let existing = hashToBuffer.get(hash);
            if (!existing) {
              const dims = readPngDimensions(pngBuffer);
              const pixelWidth = dims ? dims.width : target.pixelWidth;
              const pixelHeight = dims ? dims.height : target.pixelHeight;
              const shortHash = hash.slice(0, 8);
              const atlasRegion = `ui/${target.slug}_${shortHash}`;
              const relPath = `${atlasRegion}.png`;
              existing = { buffer: pngBuffer, atlasRegion, relPath, pixelWidth, pixelHeight, hash };
              hashToBuffer.set(hash, existing);
            }

            bakedAssets.set(target.extractIndex, {
              atlasRegion: existing.atlasRegion,
              relPath: existing.relPath,
              pixelWidth: existing.pixelWidth,
              pixelHeight: existing.pixelHeight,
              hash: existing.hash,
            });
          } finally {
            await page.evaluate((idx) => {
              const el = document.querySelector(`[data-bring-extract-idx="${idx}"]`);
              if (el) {
                el.removeAttribute('data-bring-bake-target');
              }
            }, target.extractIndex);
          }
        }
      } finally {
        await page.evaluate(() => {
          document.documentElement.classList.remove('__bring-baking');
          const styleEl = document.getElementById('__bring_ui_bake_style');
          if (styleEl) {
            styleEl.remove();
          }
          document.querySelectorAll('[data-bring-bake-target]').forEach((el) => {
            el.removeAttribute('data-bring-bake-target');
          });
        });
      }
    }

    return { snapshot, bakedAssets, hashToBuffer };
  } finally {
    await browser.close();
  }
}

function resolveBringPackerInvocation(rawAssetsDir, outputBpackPath) {
  const exeName = process.platform === 'win32' ? 'BringPacker.exe' : 'BringPacker';
  // 1. Check sibling to this script or in repo Release output
  const repoRoot = path.resolve(__dirname, '..', '..');
  const csprojPath = path.join(repoRoot, 'tools', 'BringPacker', 'BringPacker.csproj');

  const pathDirs = (process.env.PATH || '').split(path.delimiter).filter(Boolean);
  for (const dir of pathDirs) {
    const candidate = path.join(dir, exeName);
    if (fs.existsSync(candidate)) {
      return {
        cmd: candidate,
        args: ['--input', rawAssetsDir, '--output', outputBpackPath],
      };
    }
  }

  if (fs.existsSync(csprojPath)) {
    return {
      cmd: 'dotnet',
      args: [
        'run',
        '--project',
        csprojPath,
        '-c',
        'Release',
        '--',
        '--input',
        rawAssetsDir,
        '--output',
        outputBpackPath,
      ],
    };
  }

  return null;
}

export async function runImport(args) {
  if (args.help) {
    printHelp();
    return { ok: true, help: true };
  }

  if (!args.html && !args.domJson) {
    throw new Error('Specify either --html <path-or-url> or --dom-json <snapshot.json>. Use --help for usage.');
  }
  if (args.html && args.domJson) {
    throw new Error('Cannot specify both --html and --dom-json at the same time.');
  }

  let snapshot;
  let bakedAssets = new Map();
  let hashToBuffer = new Map();

  if (args.html) {
    const captured = await captureHtmlWithPlaywright(args);
    snapshot = captured.snapshot;
    bakedAssets = captured.bakedAssets;
    hashToBuffer = captured.hashToBuffer;
  } else {
    const jsonPath = path.resolve(args.domJson);
    if (!fs.existsSync(jsonPath)) {
      throw new Error(`DOM snapshot JSON file not found: '${args.domJson}'.`);
    }
    snapshot = readJsonWithoutBom(jsonPath);
  }

  const compiled = compileDomToBring(snapshot, {
    renderMode: args.renderMode,
    bakeScale: args.bakeScale,
    fontBasePx: args.fontBasePx,
    referenceWidth: args.widthExplicit ? args.width : undefined,
    referenceHeight: args.heightExplicit ? args.height : undefined,
    scaleMode: args.scaleMode || undefined,
    scaleMatch: args.scaleMatch !== null ? args.scaleMatch : undefined,
    name: args.name || undefined,
    bakedAssets,
  });

  if (compiled.errors.length > 0) {
    throw new Error(`Compiled .ui.json failed schema validation:\n  - ${compiled.errors.join('\n  - ')}`);
  }

  // Derive default output paths
  const sourceStem = args.name
    ? sanitizeSlug(args.name, 'layout')
    : args.html && !/^https?:\/\//i.test(args.html)
      ? sanitizeSlug(path.basename(args.html, path.extname(args.html)), 'layout')
      : args.domJson
        ? sanitizeSlug(path.basename(args.domJson).replace(/\.snapshot\.json$/i, '').replace(/\.json$/i, ''), 'layout')
        : sanitizeSlug(compiled.uiJson.name, 'layout');

  let outUiJsonPath = args.out ? path.resolve(args.out) : null;
  let rawAssetsDir = args.rawAssets ? path.resolve(args.rawAssets) : null;

  if (args.project) {
    const projectRoot = path.resolve(args.project);
    if (!outUiJsonPath) {
      outUiJsonPath = path.join(projectRoot, 'assets', 'ui', `${sourceStem}.ui.json`);
    }
    if (!rawAssetsDir) {
      rawAssetsDir = path.join(projectRoot, 'raw_assets', args.bundle);
    }
  } else if (!outUiJsonPath) {
    outUiJsonPath = path.resolve(`${sourceStem}.ui.json`);
  }

  // Prepare merged pack.json manifest if rawAssetsDir is set and we have baked/referenced sprites
  let mergedPack = null;
  let packJsonPath = null;
  if (rawAssetsDir && compiled.packSprites.length > 0) {
    packJsonPath = path.join(rawAssetsDir, 'pack.json');
    let existingPack = null;
    if (fs.existsSync(packJsonPath)) {
      existingPack = readJsonWithoutBom(packJsonPath);
    }
    mergedPack = mergePackManifest(existingPack, compiled.packSprites);
  }

  if (!args.dryRun) {
    // 1. Write deduplicated baked PNGs (live mode)
    if (rawAssetsDir && hashToBuffer.size > 0) {
      for (const item of hashToBuffer.values()) {
        const pngOut = path.join(rawAssetsDir, ...item.relPath.split('/'));
        atomicWriteFile(pngOut, item.buffer);
      }
    }

    // 2. Write merged pack.json atomically
    if (packJsonPath && mergedPack) {
      atomicWriteFile(packJsonPath, `${JSON.stringify(mergedPack, null, 2)}\n`);
    }

    // 3. Write compiled .ui.json atomically
    atomicWriteFile(outUiJsonPath, `${JSON.stringify(compiled.uiJson, null, 2)}\n`);

    // 4. Optional BringPacker step
    if (args.pack) {
      if (!rawAssetsDir) {
        throw new Error('--pack requires --project <gameRoot> or --raw-assets <bundleDir>.');
      }
      const bpackOut = args.packOut
        ? path.resolve(args.packOut)
        : args.project
          ? path.join(path.resolve(args.project), 'bundles', `${args.bundle}.bpack`)
          : path.resolve(rawAssetsDir, '..', '..', 'bundles', `${args.bundle}.bpack`);
      const inv = resolveBringPackerInvocation(rawAssetsDir, bpackOut);
      if (!inv) {
        console.warn('[BringUiImport] WARNING: --pack requested, but neither BringPacker executable nor BringPacker.csproj was found.');
      } else {
        console.log(`[BringUiImport] Running BringPacker -> ${bpackOut}`);
        const res = spawnSync(inv.cmd, inv.args, { stdio: 'inherit' });
        if (res.status !== 0) {
          throw new Error(`BringPacker exited with code ${res.status}.`);
        }
      }
    }
  }

  // Summary report
  const dryPrefix = args.dryRun ? '[DRY RUN] ' : '';
  console.log(
    `${dryPrefix}[BringUiImport] Compiled '${compiled.uiJson.name}' (${compiled.uiJson.referenceWidth}x${compiled.uiJson.referenceHeight}, ${compiled.uiJson.scaleMode}): ` +
      `${compiled.stats.nodeCount} nodes, ${compiled.stats.bakedNodeCount} baked (${compiled.stats.uniqueBakedSpriteCount} unique sprites), ` +
      `${compiled.stats.shaderNodeCount} shader, ${compiled.stats.solidNodeCount} solid.`
  );
  console.log(`${dryPrefix}[BringUiImport] UI Layout -> ${outUiJsonPath}`);
  if (packJsonPath) {
    console.log(`${dryPrefix}[BringUiImport] Pack Manifest -> ${packJsonPath}`);
  }
  if (args.domJson && compiled.stats.bakedNodeCount > 0 && hashToBuffer.size === 0) {
    console.log(
      `[BringUiImport] Note: offline --dom-json mode emitted deterministic atlasRegion keys (${compiled.stats.uniqueBakedSpriteCount} sprites) without writing PNG files. Run with --html to bake PNGs.`
    );
  }
  for (const w of compiled.warnings) {
    console.warn(`[BringUiImport] WARN: ${w}`);
  }

  return {
    ok: true,
    outUiJsonPath,
    packJsonPath,
    compiled,
    mergedPack,
    writtenPngCount: hashToBuffer.size,
  };
}

// Direct CLI entrypoint guard
const isDirectMain =
  process.argv[1] && path.resolve(process.argv[1]) === path.resolve(__filename);

if (isDirectMain) {
  try {
    const parsed = parseCliArgs(process.argv.slice(2));
    await runImport(parsed);
  } catch (err) {
    console.error(`[BringUiImport] ERROR: ${err?.message || err}`);
    process.exit(1);
  }
}
