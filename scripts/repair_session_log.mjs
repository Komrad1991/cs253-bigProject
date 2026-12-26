// Repairs stored DSH sessions whose tool results contain NUL bytes and stray
// control characters (a mis-decoded UTF-16 console capture such as `wsl.exe`).
// Such a transcript makes every later model request fail with HTTP 400.
//
// Usage (Node 22+ with zstd, or the DSH runtime):
//   ELECTRON_RUN_AS_NODE=1 "<DSH_NODE_EXECUTABLE>" scripts/repair_session_log.mjs <session.v4.jsonl.zstd> [...]
//
// The original file is kept next to the repaired one as *.bak-<timestamp>.

import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import { sanitizeText } from '../dsh-bundle/dsh-tool-output-sanitizer/index.js';

const CONTROL = /[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]/;

const TEXT_ROLES = new Set(['user', 'assistant', 'tool', 'system', 'developer']);

function cleanBlock(block) {
  if (!block || typeof block !== 'object') return 0;
  if ((block.type === 'text' || block.type === 'reasoning') && typeof block.text === 'string' && CONTROL.test(block.text)) {
    block.text = sanitizeText(block.text);
    return 1;
  }
  return 0;
}

function cleanMessage(message) {
  if (!message || typeof message !== 'object' || !TEXT_ROLES.has(message.role)) return 0;
  if (!Array.isArray(message.content)) return 0;
  let changed = 0;
  for (const block of message.content) changed += cleanBlock(block);
  return changed;
}

function cleanEvent(event) {
  let changed = 0;
  const data = event?.data;
  if (!data || typeof data !== 'object') return 0;
  changed += cleanMessage(data.message);
  for (const entry of Array.isArray(data.inserted) ? data.inserted : []) changed += cleanMessage(entry);
  for (const block of Array.isArray(data.content) ? data.content : []) changed += cleanBlock(block);
  return changed;
}

function repair(file) {
  const raw = fs.readFileSync(file);
  let text;
  try {
    text = zlib.zstdDecompressSync(raw).toString('utf8');
  } catch (error) {
    console.error(`skip ${file}: ${error.message}`);
    return;
  }
  const lines = text.split('\n');
  let blocks = 0;
  let events = 0;
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    if (!line.trim()) continue;
    let event;
    try {
      event = JSON.parse(line);
    } catch {
      continue;
    }
    const changed = cleanEvent(event);
    if (changed > 0) {
      blocks += changed;
      events += 1;
      lines[i] = JSON.stringify(event);
    }
  }
  if (blocks === 0) {
    console.log(`clean ${file}`);
    return;
  }
  const stamp = new Date().toISOString().replace(/[:.]/g, '-');
  fs.copyFileSync(file, `${file}.bak-${stamp}`);
  const packed = zlib.zstdCompressSync(Buffer.from(lines.join('\n'), 'utf8'));
  const temp = `${file}.tmp`;
  fs.writeFileSync(temp, packed);
  fs.renameSync(temp, file);
  console.log(`repaired ${file}: ${blocks} block(s) in ${events} event(s), backup ${path.basename(file)}.bak-${stamp}`);
}

const targets = process.argv.slice(2);
if (targets.length === 0) {
  console.error('usage: repair_session_log.mjs <session.v4.jsonl.zstd> [...]');
  process.exit(2);
}
for (const target of targets) repair(target);
