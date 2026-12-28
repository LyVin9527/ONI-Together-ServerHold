import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import type { BackupBarrierMeta, BackupItem } from './types.js';

export interface SidecarSpec {
  id: string;
  mode: 'append' | 'replace_ext';
  suffix: string;
  isPng?: boolean;
}

/**
 * All sidecar files that travel with a `.sav` file (colony save or QuickSL checkpoint).
 *
 * Includes:
 * - C# `CheckpointTimelineMeta.SidecarSuffix` (`<file>.sav.timeline.bin`, plus stem fallback `<stem>.timeline.bin`)
 * - Stage 1 barrier metadata (`<file>.sav.barrier.json` and `<stem>.barrier.json`)
 * - Legacy JSON timeline sidecars (`<file>.sav.timeline.json` and `<stem>.timeline.json`)
 * - `VerifiedSave.BackupSuffix` (`<file>.sav.bak`)
 * - Colony preview image (`<stem>.png`, controlled via `includePng`)
 */
export const SAV_SIDECAR_SPECS: readonly SidecarSpec[] = [
  { id: 'sav_timeline_bin', mode: 'append', suffix: '.timeline.bin' },
  { id: 'stem_timeline_bin', mode: 'replace_ext', suffix: '.timeline.bin' },
  { id: 'sav_barrier_json', mode: 'append', suffix: '.barrier.json' },
  { id: 'stem_barrier_json', mode: 'replace_ext', suffix: '.barrier.json' },
  { id: 'sav_timeline_json', mode: 'append', suffix: '.timeline.json' },
  { id: 'stem_timeline_json', mode: 'replace_ext', suffix: '.timeline.json' },
  { id: 'sav_bak', mode: 'append', suffix: '.bak' },
  { id: 'stem_png', mode: 'replace_ext', suffix: '.png', isPng: true },
];

export function stripUtf8Bom(text: string): string {
  return text.startsWith('\uFEFF') ? text.slice(1) : text;
}

export function parseJsonBomSafe<T = unknown>(raw: string): T {
  return JSON.parse(stripUtf8Bom(raw)) as T;
}

export function isForbiddenIdentityFile(relPath: string): boolean {
  const base = path.posix.basename(relPath.replace(/\\/g, '/')).toLowerCase();
  return base === 'player_key.txt';
}

/**
 * Matches C# `QuickCheckpointRules.IsWorkFile` plus atomic/temporary save writes
 * that must never be listed as checkpoints or copied into backups/exports.
 */
export function isWorkOrTempFile(fileNameOrPath: string): boolean {
  const base = path.posix.basename(fileNameOrPath.replace(/\\/g, '/')).toLowerCase();
  if (!base) return true;
  if (base.endsWith('.tmp')) return true;
  if (base.endsWith('.tmp.sav')) return true;
  if (base.startsWith('cp_splice_')) return true;
  if (base.startsWith('~adopt_') && base.endsWith('.part')) return true;
  return false;
}

/**
 * Single source of truth for files permitted inside colony imports, exports, backups, and live-syncs.
 * Excludes personal identity files (`player_key.txt`), temporary work files, and unknown executables.
 */
export function isAllowedColonyFile(relPath: string): boolean {
  if (!relPath || isForbiddenIdentityFile(relPath)) return false;
  const base = path.posix.basename(relPath.replace(/\\/g, '/')).toLowerCase();
  if (isWorkOrTempFile(base)) return false;
  if (base.endsWith('.sav')) return true;
  if (base.endsWith('.sav.bak')) return true;
  if (base.endsWith('.timeline.bin')) return true;
  if (base.endsWith('.barrier.json')) return true;
  if (base.endsWith('.json')) return true;
  if (base.endsWith('.jsonl')) return true;
  if (base.endsWith('.png')) return true;
  return false;
}

/**
 * Given a filename inside a save or checkpoint directory, returns the owner `.sav` filename
 * if the file is a paired `.sav` sidecar, or `null` for non-sidecar files (e.g. `manifest.json`,
 * `events.jsonl`, `rocket-registry.json`, `.png`).
 */
export function ownerSavNameForSidecar(fileName: string): string | null {
  const base = path.posix.basename(fileName.replace(/\\/g, '/'));
  const lower = base.toLowerCase();
  if (!base || isWorkOrTempFile(base)) return null;

  // Order matters: check `.sav.<suffix>` forms before `<stem>.<suffix>` forms!
  if (lower.endsWith('.sav.timeline.bin')) return base.slice(0, -'.timeline.bin'.length);
  if (lower.endsWith('.timeline.bin')) return `${base.slice(0, -'.timeline.bin'.length)}.sav`;

  if (lower.endsWith('.sav.barrier.json')) return base.slice(0, -'.barrier.json'.length);
  if (lower.endsWith('.barrier.json')) return `${base.slice(0, -'.barrier.json'.length)}.sav`;

  if (lower.endsWith('.sav.timeline.json')) return base.slice(0, -'.timeline.json'.length);
  if (lower.endsWith('.timeline.json')) return `${base.slice(0, -'.timeline.json'.length)}.sav`;

  if (lower.endsWith('.sav.bak')) return base.slice(0, -'.bak'.length);

  return null;
}

export function resolveSidecarPath(savPath: string, spec: SidecarSpec): string {
  if (spec.mode === 'append') {
    return `${savPath}${spec.suffix}`;
  }
  return savPath.replace(/\.sav$/i, spec.suffix);
}

export function listExistingSidecars(
  savPath: string,
  opts?: { includePng?: boolean },
): string[] {
  const includePng = opts?.includePng ?? false;
  const out: string[] = [];
  for (const spec of SAV_SIDECAR_SPECS) {
    if (spec.isPng && !includePng) continue;
    const candidate = resolveSidecarPath(savPath, spec);
    if (fs.existsSync(candidate) && fs.statSync(candidate).isFile()) {
      out.push(candidate);
    }
  }
  return out;
}

export function copyFileAtomic(srcPath: string, dstPath: string): void {
  const dir = path.dirname(dstPath);
  fs.mkdirSync(dir, { recursive: true });
  const suffix = crypto.randomBytes(4).toString('hex');
  const tmpPath = `${dstPath}.${process.pid}.${Date.now()}.${suffix}.tmp`;
  try {
    fs.copyFileSync(srcPath, tmpPath);
    fs.renameSync(tmpPath, dstPath);
  } catch (err) {
    try {
      if (fs.existsSync(tmpPath)) fs.unlinkSync(tmpPath);
    } catch {
      // ignore cleanup error
    }
    throw err;
  }
}

export interface CopySaveWithSidecarsOptions {
  includePng?: boolean;
  removeStaleSidecars?: boolean;
  keepExistingPngWhenSourceMissing?: boolean;
}

export interface CopySaveWithSidecarsResult {
  copiedSidecars: string[];
  removedStaleSidecars: string[];
}

/**
 * Copies `srcSavPath` -> `dstSavPath` atomically along with ALL paired sidecars
 * (`.sav.timeline.bin`, `.timeline.bin`, `.sav.barrier.json`, `.barrier.json`,
 * `.sav.timeline.json`, `.timeline.json`, `.sav.bak`, and optionally `.png`).
 *
 * When `removeStaleSidecars` is true, any existing sidecar paired with `dstSavPath`
 * that does not exist on `srcSavPath` is removed so overwritten saves never keep
 * mismatched metadata from an older/newer timeline.
 */
export function copySaveWithSidecars(
  srcSavPath: string,
  dstSavPath: string,
  opts?: CopySaveWithSidecarsOptions,
): CopySaveWithSidecarsResult {
  const includePng = opts?.includePng ?? true;
  const removeStale = opts?.removeStaleSidecars ?? false;
  const keepPng = opts?.keepExistingPngWhenSourceMissing ?? true;

  copyFileAtomic(srcSavPath, dstSavPath);

  const copiedSidecars: string[] = [];
  const removedStaleSidecars: string[] = [];

  for (const spec of SAV_SIDECAR_SPECS) {
    if (spec.isPng && !includePng) continue;
    const srcSc = resolveSidecarPath(srcSavPath, spec);
    const dstSc = resolveSidecarPath(dstSavPath, spec);
    if (fs.existsSync(srcSc) && fs.statSync(srcSc).isFile()) {
      copyFileAtomic(srcSc, dstSc);
      copiedSidecars.push(dstSc);
    } else if (removeStale && !(spec.isPng && keepPng)) {
      if (fs.existsSync(dstSc) && fs.statSync(dstSc).isFile()) {
        fs.unlinkSync(dstSc);
        removedStaleSidecars.push(dstSc);
      }
    }
  }

  return { copiedSidecars, removedStaleSidecars };
}

function moveFileSafe(srcPath: string, dstPath: string): void {
  fs.mkdirSync(path.dirname(dstPath), { recursive: true });
  try {
    fs.renameSync(srcPath, dstPath);
  } catch (err) {
    const code = (err as NodeJS.ErrnoException)?.code;
    if (code === 'EXDEV' || code === 'EPERM' || code === 'EACCES') {
      copyFileAtomic(srcPath, dstPath);
      fs.unlinkSync(srcPath);
      return;
    }
    throw err;
  }
}

export interface RenameSaveWithSidecarsResult {
  movedSidecars: string[];
  removedStaleSidecars: string[];
}

/**
 * Renames/moves `srcSavPath` -> `dstSavPath` along with all paired sidecars,
 * leaving zero orphaned sidecars at the old path and no stale sidecars at the destination.
 */
export function renameSaveWithSidecars(
  srcSavPath: string,
  dstSavPath: string,
  opts?: { includePng?: boolean; removeStaleSidecars?: boolean },
): RenameSaveWithSidecarsResult {
  const includePng = opts?.includePng ?? true;
  const removeStale = opts?.removeStaleSidecars ?? true;

  if (path.resolve(srcSavPath).toLowerCase() === path.resolve(dstSavPath).toLowerCase()) {
    return { movedSidecars: [], removedStaleSidecars: [] };
  }

  moveFileSafe(srcSavPath, dstSavPath);

  const movedSidecars: string[] = [];
  const removedStaleSidecars: string[] = [];

  for (const spec of SAV_SIDECAR_SPECS) {
    if (spec.isPng && !includePng) continue;
    const srcSc = resolveSidecarPath(srcSavPath, spec);
    const dstSc = resolveSidecarPath(dstSavPath, spec);
    if (fs.existsSync(srcSc) && fs.statSync(srcSc).isFile()) {
      moveFileSafe(srcSc, dstSc);
      movedSidecars.push(dstSc);
    } else if (removeStale && fs.existsSync(dstSc) && fs.statSync(dstSc).isFile()) {
      fs.unlinkSync(dstSc);
      removedStaleSidecars.push(dstSc);
    }
  }

  return { movedSidecars, removedStaleSidecars };
}

/**
 * Deletes `savPath` along with ALL paired sidecars and any leftover `.tmp` work files
 * specifically targeting `savPath` or its sidecars.
 */
export function deleteSaveWithSidecars(
  savPath: string,
  opts?: { includePng?: boolean },
): string[] {
  const includePng = opts?.includePng ?? false;
  const deleted: string[] = [];

  const tryDelete = (target: string) => {
    try {
      if (fs.existsSync(target) && fs.statSync(target).isFile()) {
        fs.unlinkSync(target);
        deleted.push(target);
      }
    } catch {
      // best effort
    }
  };

  tryDelete(savPath);
  tryDelete(`${savPath}.tmp`);

  for (const spec of SAV_SIDECAR_SPECS) {
    if (spec.isPng && !includePng) continue;
    const sc = resolveSidecarPath(savPath, spec);
    tryDelete(sc);
    tryDelete(`${sc}.tmp`);
  }

  return deleted;
}

/**
 * Removes orphaned `.sav` sidecar files in `dir` whose owner `.sav` is missing.
 * Non-sidecar files (e.g. `UniverseLedger/*`, `manifest.json`, `.png`) and active `.tmp`
 * files are left untouched.
 */
export function pruneOrphanedSidecars(dir: string): string[] {
  if (!dir || !fs.existsSync(dir) || !fs.statSync(dir).isDirectory()) return [];

  const entries = fs.readdirSync(dir, { withFileTypes: true });
  const savNamesLower = new Set<string>();
  for (const ent of entries) {
    if (!ent.isFile()) continue;
    if (ent.name.toLowerCase().endsWith('.sav') && !isWorkOrTempFile(ent.name)) {
      savNamesLower.add(ent.name.toLowerCase());
    }
  }

  const removed: string[] = [];
  for (const ent of entries) {
    if (!ent.isFile()) continue;
    const owner = ownerSavNameForSidecar(ent.name);
    if (!owner) continue;
    if (!savNamesLower.has(owner.toLowerCase())) {
      const full = path.join(dir, ent.name);
      try {
        fs.unlinkSync(full);
        removed.push(full);
      } catch {
        // best effort
      }
    }
  }
  return removed;
}

// =========================================================================
// Checkpoint Filename & C# Binary `CheckpointTimelineMeta` Sidecar Parser
// =========================================================================

export type CheckpointKind = 'checkpoint_auto' | 'checkpoint_manual' | 'checkpoint_prereload' | 'checkpoint';

export interface ParsedCheckpointName {
  kind: CheckpointKind;
  cycle?: number;
  cyclePercent?: number;
  timestampMs?: number;
}

/**
 * Parses both C# `QuickCheckpointRules.FormatFileName` (`cp_<auto|manual|presl>_yyyyMMdd_HHmmss_cXXXX_pXX.sav`)
 * and legacy formats (`cp_prereload_...`, `c77p10`).
 */
export function parseCheckpointFilename(fileName: string): ParsedCheckpointName {
  const lower = fileName.toLowerCase();
  let kind: CheckpointKind = 'checkpoint';
  if (lower.startsWith('cp_auto_')) kind = 'checkpoint_auto';
  else if (lower.startsWith('cp_manual_')) kind = 'checkpoint_manual';
  else if (lower.startsWith('cp_presl_') || lower.startsWith('cp_prereload_')) kind = 'checkpoint_prereload';

  let cycle: number | undefined;
  let cyclePercent: number | undefined;
  const cpMatch = fileName.match(/(?:^|_)c(\d+)(?:_?p(\d+))?(?=[._]|$)/i);
  if (cpMatch) {
    cycle = Number(cpMatch[1]);
    if (cpMatch[2] !== undefined) cyclePercent = Number(cpMatch[2]);
  }

  let timestampMs: number | undefined;
  const tsMatch = fileName.match(/_(\d{4})(\d{2})(\d{2})_(\d{2})(\d{2})(\d{2})(?=_|\.)/);
  if (tsMatch) {
    const [, y, mo, d, h, mi, s] = tsMatch;
    const dt = new Date(Number(y), Number(mo) - 1, Number(d), Number(h), Number(mi), Number(s));
    if (Number.isFinite(dt.getTime())) {
      timestampMs = dt.getTime();
    }
  }

  return { kind, cycle, cyclePercent, timestampMs };
}

export interface ParsedTimelineWorld {
  worldId: number;
  worldName: string;
  ownerKey: string;
  ownerName: string;
  activeSeconds: number;
  activeCycle: number;
  activeCyclePercent: number;
  isPaused: boolean;
}

export interface ParsedTimelineMeta {
  formatVersion: number;
  fileName: string;
  kindByte?: number;
  fileSizeBytes?: number;
  timestampLocalTicks?: bigint;
  globalTimeSeconds?: number;
  globalCycle?: number;
  globalCyclePercent?: number;
  worlds: ParsedTimelineWorld[];
}

function read7BitEncodedInt(buf: Buffer, state: { offset: number }): number {
  let result = 0;
  let shift = 0;
  for (let i = 0; i < 5; i++) {
    if (state.offset >= buf.length) {
      throw new Error('Unexpected EOF reading 7-bit length');
    }
    const b = buf[state.offset++];
    if (i === 4 && (b & 0xf0) !== 0) {
      throw new Error('7-bit encoded integer overflow');
    }
    result |= (b & 0x7f) << shift;
    if ((b & 0x80) === 0) {
      return result >>> 0;
    }
    shift += 7;
  }
  throw new Error('Malformed 7-bit encoded integer');
}

function write7BitEncodedInt(value: number): Buffer {
  const bytes: number[] = [];
  let v = value >>> 0;
  while (v >= 0x80) {
    bytes.push((v & 0x7f) | 0x80);
    v >>>= 7;
  }
  bytes.push(v);
  return Buffer.from(bytes);
}

function readDotNetString(buf: Buffer, state: { offset: number }): string {
  const byteLen = read7BitEncodedInt(buf, state);
  if (byteLen > buf.length - state.offset) {
    throw new Error(`String length ${byteLen} exceeds remaining buffer`);
  }
  const str = buf.subarray(state.offset, state.offset + byteLen).toString('utf8');
  state.offset += byteLen;
  return str;
}

function writeDotNetString(value: string): Buffer {
  const strBuf = Buffer.from(value || '', 'utf8');
  return Buffer.concat([write7BitEncodedInt(strBuf.length), strBuf]);
}

function ensureBytes(buf: Buffer, offset: number, needed: number): void {
  if (offset + needed > buf.length) {
    throw new Error(`Unexpected EOF (need ${needed} bytes at ${offset}, length=${buf.length})`);
  }
}

/**
 * Decodes C# `Shared.SharedUniverse.CheckpointTimelineMeta` binary sidecar (`.sav.timeline.bin`).
 */
export function parseCheckpointTimelineBin(buf: Buffer): ParsedTimelineMeta {
  const state = { offset: 0 };
  ensureBytes(buf, state.offset, 4);
  const formatVersion = buf.readInt32LE(state.offset);
  state.offset += 4;
  if (formatVersion !== 1) {
    throw new Error(`Unsupported CheckpointTimelineMeta version ${formatVersion}`);
  }

  const fileName = readDotNetString(buf, state);

  ensureBytes(buf, state.offset, 1 + 8 + 8 + 8 + 4 + 4 + 4);
  const kindByte = buf.readUInt8(state.offset);
  state.offset += 1;
  const fileSizeBytes = Number(buf.readBigInt64LE(state.offset));
  state.offset += 8;
  const timestampLocalTicks = buf.readBigInt64LE(state.offset);
  state.offset += 8;
  const globalTimeSeconds = buf.readDoubleLE(state.offset);
  state.offset += 8;
  const globalCycle = buf.readInt32LE(state.offset);
  state.offset += 4;
  const globalCyclePercent = buf.readInt32LE(state.offset);
  state.offset += 4;
  const worldCount = buf.readInt32LE(state.offset);
  state.offset += 4;

  if (worldCount < 0 || worldCount > 256) {
    throw new Error(`Invalid checkpoint world count ${worldCount}`);
  }

  const worlds: ParsedTimelineWorld[] = [];
  for (let i = 0; i < worldCount; i++) {
    ensureBytes(buf, state.offset, 4);
    const worldId = buf.readInt32LE(state.offset);
    state.offset += 4;
    const worldName = readDotNetString(buf, state);
    const ownerKey = readDotNetString(buf, state);
    const ownerName = readDotNetString(buf, state);
    ensureBytes(buf, state.offset, 8 + 4 + 4 + 1);
    const activeSeconds = buf.readDoubleLE(state.offset);
    state.offset += 8;
    const activeCycle = buf.readInt32LE(state.offset);
    state.offset += 4;
    const activeCyclePercent = buf.readInt32LE(state.offset);
    state.offset += 4;
    const isPaused = buf.readUInt8(state.offset) !== 0;
    state.offset += 1;

    worlds.push({
      worldId,
      worldName,
      ownerKey,
      ownerName,
      activeSeconds,
      activeCycle,
      activeCyclePercent,
      isPaused,
    });
  }

  return {
    formatVersion,
    fileName,
    kindByte,
    fileSizeBytes,
    timestampLocalTicks,
    globalTimeSeconds,
    globalCycle,
    globalCyclePercent,
    worlds,
  };
}

/**
 * Encodes a `CheckpointTimelineMeta` v1 binary buffer byte-for-byte compatible with C# `BinaryWriter`.
 */
export function encodeCheckpointTimelineBin(meta: {
  fileName: string;
  kindByte?: number;
  fileSizeBytes?: number;
  timestampLocalTicks?: bigint;
  globalTimeSeconds?: number;
  globalCycle: number;
  globalCyclePercent: number;
  worlds: Array<{
    worldId: number;
    worldName: string;
    ownerKey?: string;
    ownerName: string;
    activeSeconds?: number;
    activeCycle: number;
    activeCyclePercent: number;
    isPaused: boolean;
  }>;
}): Buffer {
  const chunks: Buffer[] = [];
  const verBuf = Buffer.alloc(4);
  verBuf.writeInt32LE(1, 0);
  chunks.push(verBuf);

  chunks.push(writeDotNetString(meta.fileName));

  const headerBuf = Buffer.alloc(1 + 8 + 8 + 8 + 4 + 4 + 4);
  let off = 0;
  headerBuf.writeUInt8(meta.kindByte ?? 0, off);
  off += 1;
  headerBuf.writeBigInt64LE(BigInt(meta.fileSizeBytes ?? 0), off);
  off += 8;
  headerBuf.writeBigInt64LE(meta.timestampLocalTicks ?? 0n, off);
  off += 8;
  headerBuf.writeDoubleLE(meta.globalTimeSeconds ?? 0, off);
  off += 8;
  headerBuf.writeInt32LE(meta.globalCycle, off);
  off += 4;
  headerBuf.writeInt32LE(meta.globalCyclePercent, off);
  off += 4;
  const worlds = meta.worlds.slice(0, 256);
  headerBuf.writeInt32LE(worlds.length, off);
  chunks.push(headerBuf);

  for (const w of worlds) {
    const idBuf = Buffer.alloc(4);
    idBuf.writeInt32LE(w.worldId, 0);
    chunks.push(idBuf);
    chunks.push(writeDotNetString(w.worldName));
    chunks.push(writeDotNetString(w.ownerKey ?? ''));
    chunks.push(writeDotNetString(w.ownerName));
    const tailBuf = Buffer.alloc(8 + 4 + 4 + 1);
    tailBuf.writeDoubleLE(w.activeSeconds ?? 0, 0);
    tailBuf.writeInt32LE(w.activeCycle, 8);
    tailBuf.writeInt32LE(w.activeCyclePercent, 12);
    tailBuf.writeUInt8(w.isPaused ? 1 : 0, 16);
    chunks.push(tailBuf);
  }

  return Buffer.concat(chunks);
}

/**
 * Reads checkpoint timeline metadata, preferring the real C# binary `.sav.timeline.bin`
 * (and `.timeline.bin`) sidecar, and falling back to legacy `.timeline.json` / `.json` sidecars.
 */
export function readCheckpointTimelineMeta(savPath: string): {
  cycle?: number;
  cyclePercent?: number;
  kindByte?: number;
  worlds?: BackupItem['worlds'];
} | null {
  const binCandidates = [
    `${savPath}.timeline.bin`,
    savPath.replace(/\.sav$/i, '.timeline.bin'),
  ];
  for (const binPath of binCandidates) {
    if (fs.existsSync(binPath) && fs.statSync(binPath).isFile()) {
      try {
        const parsed = parseCheckpointTimelineBin(fs.readFileSync(binPath));
        return {
          cycle: parsed.globalCycle,
          cyclePercent: parsed.globalCyclePercent,
          kindByte: parsed.kindByte,
          worlds: parsed.worlds.map((w) => ({
            worldId: w.worldId,
            worldName: w.worldName,
            ownerName: w.ownerName,
            activeCycle: w.activeCycle,
            activeCyclePercent: w.activeCyclePercent,
            isPaused: w.isPaused,
          })),
        };
      } catch {
        // ignore malformed binary sidecar and try fallback
      }
    }
  }

  const jsonCandidates = [
    `${savPath}.timeline.json`,
    savPath.replace(/\.sav$/i, '.timeline.json'),
  ];
  const baseLower = path.basename(savPath).toLowerCase();
  if (baseLower.startsWith('cp_')) {
    jsonCandidates.push(savPath.replace(/\.sav$/i, '.json'));
  }

  for (const sc of jsonCandidates) {
    if (fs.existsSync(sc) && fs.statSync(sc).isFile()) {
      try {
        const scData = parseJsonBomSafe<Record<string, unknown>>(fs.readFileSync(sc, 'utf8'));
        const wList = (scData.Worlds || scData.worlds) as Array<Record<string, unknown>> | undefined;
        const cycle =
          typeof scData.GlobalCycle === 'number'
            ? scData.GlobalCycle
            : typeof scData.globalCycle === 'number'
              ? scData.globalCycle
              : undefined;
        const cyclePercent =
          typeof scData.GlobalCyclePercent === 'number'
            ? scData.GlobalCyclePercent
            : typeof scData.globalCyclePercent === 'number'
              ? scData.globalCyclePercent
              : undefined;
        const worlds = Array.isArray(wList)
          ? wList.map((w) => ({
              worldId: Number(w.WorldId ?? w.worldId ?? 0),
              worldName: String(w.WorldName ?? w.worldName ?? ''),
              ownerName: String(w.OwnerName ?? w.ownerName ?? ''),
              activeCycle: Number(w.ActiveCycle ?? w.activeCycle ?? 0),
              activeCyclePercent: Number(w.ActiveCyclePercent ?? w.activeCyclePercent ?? 0),
              isPaused: Boolean(w.IsPaused ?? w.isPaused ?? false),
            }))
          : undefined;
        return { cycle, cyclePercent, worlds };
      } catch {
        // ignore malformed JSON sidecar
      }
    }
  }

  return null;
}

/**
 * Reads Stage 1 host-private barrier metadata sidecar (`.sav.barrier.json` or `.barrier.json`),
 * stripping any UTF-8 BOM defensively.
 */
export function readCheckpointBarrierMeta(savPath: string): BackupBarrierMeta | null {
  const candidates = [
    `${savPath}.barrier.json`,
    savPath.replace(/\.sav$/i, '.barrier.json'),
  ];
  for (const p of candidates) {
    if (!fs.existsSync(p) || !fs.statSync(p).isFile()) continue;
    try {
      const data = parseJsonBomSafe<Record<string, unknown>>(fs.readFileSync(p, 'utf8'));
      if (!data || typeof data !== 'object') continue;
      return {
        version: typeof data.version === 'number' ? data.version : undefined,
        checkpointId: typeof data.checkpointId === 'string' ? data.checkpointId : undefined,
        branchId: typeof data.branchId === 'string' ? data.branchId : undefined,
        eventSeq: typeof data.eventSeq === 'number' ? data.eventSeq : undefined,
        topologyRevision: typeof data.topologyRevision === 'number' ? data.topologyRevision : undefined,
        coverage: typeof data.coverage === 'string' ? data.coverage : undefined,
        reason: typeof data.reason === 'string' ? data.reason : undefined,
      };
    } catch {
      // ignore malformed barrier JSON
    }
  }
  return null;
}
