// Tool output sanitizer for DeepSeek Harness.
//
// Windows console helpers such as `wsl.exe` write UTF-16 output that some tools
// capture as raw bytes. The result then contains NUL bytes and stray C0 control
// characters, which model providers reject with HTTP 400 (INVALID_REQUEST).
// Because the whole transcript is resent on every step, one such result poisons
// the session permanently. This plugin removes those characters from tool
// results before they are stored, and repairs any already-poisoned history
// right before a step is sent.

import { appendFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

/** Control characters that must never reach a model request. */
const CONTROL = /[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]/g;
const CONTROL_TEST = /[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]/;
const SCORE_BAD = /[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f\ufffd]/g;
/**
 * Characters that a wrong UTF-16 guess produces: CJK, Hangul, fullwidth forms
 * and private use. They are penalized so a bad alignment loses to plain
 * stripping, while correctly decoded Cyrillic (and ordinary Latin) wins.
 */
const SCORE_ODD = /[\u2e80-\u9fff\ua960-\ua97f\uac00-\ud7ff\uf900-\ufaff\ufe30-\ufe4f\uff00-\uffef\ue000-\uf8ff]/g;

const DEFAULTS = {
  repairUtf16: true,
  maxScanChars: 400000,
  debug: false,
};

export const name = 'tool-output-sanitizer';

function penalty(text) {
  const bad = text.match(SCORE_BAD);
  const odd = text.match(SCORE_ODD);
  return (bad ? bad.length : 0) * 10 + (odd ? odd.length : 0) * 4;
}

function stripControl(text) {
  return text.replace(CONTROL, '');
}

/** Decode a string whose characters are the raw bytes of UTF-16 output. */
function decodeUtf16(text, bigEndian) {
  const length = text.length - (text.length % 2);
  if (length < 4) return undefined;
  const bytes = Buffer.allocUnsafe(length);
  for (let i = 0; i < length; i++) bytes[i] = text.charCodeAt(i) & 0xff;
  if (bigEndian) {
    for (let i = 0; i + 1 < length; i += 2) {
      const b = bytes[i];
      bytes[i] = bytes[i + 1];
      bytes[i + 1] = b;
    }
  }
  const decoded = bytes.toString('utf16le');
  if (!decoded) return undefined;
  return decoded;
}

function repairLine(line, repairUtf16) {
  if (!CONTROL_TEST.test(line)) return line;
  const stripped = stripControl(line);
  if (!repairUtf16) return stripped;

  // Prefer a decoded line: a correct guess restores real text, and a wrong one
  // loses on the penalty it collects from CJK, private-use and control chars.
  let best = stripped;
  let bestPenalty = penalty(stripped);
  for (const candidate of [decodeUtf16(line, true), decodeUtf16(line, false)]) {
    if (candidate === undefined) continue;
    const score = penalty(candidate);
    if (score <= bestPenalty) {
      bestPenalty = score;
      best = candidate;
    }
  }
  return best;
}

/** Return text without characters that break a model request. */
export function sanitizeText(text, options = DEFAULTS) {
  if (typeof text !== 'string' || !CONTROL_TEST.test(text)) return text;
  if (text.length > (options.maxScanChars ?? DEFAULTS.maxScanChars)) return stripControl(text);
  const repair = options.repairUtf16 ?? DEFAULTS.repairUtf16;
  return text.split('\n').map(line => repairLine(line, repair)).join('\n');
}

function sanitizeBlocks(blocks) {
  if (!Array.isArray(blocks)) return blocks;
  let changed = false;
  const next = blocks.map(block => {
    if (block?.type !== 'text' || typeof block.text !== 'string') return block;
    const text = sanitizeText(block.text);
    if (text === block.text) return block;
    changed = true;
    return { ...block, text };
  });
  return changed ? next : blocks;
}

function sanitizeMessages(messages) {
  if (!Array.isArray(messages)) return messages;
  let changed = false;
  const next = messages.map(message => {
    const content = sanitizeBlocks(message?.content);
    if (content === message?.content) return message;
    changed = true;
    return { ...message, content };
  });
  return changed ? next : messages;
}

/**
 * A waterfall listener that only passes `next()` through receives no content
 * of its own: the text the pipeline materializes comes from the tool result.
 * So the result content is the fallback source of the blocks to clean.
 */
function cleanDecision(decision, fallbackContent) {
  if (decision?.kind !== 'accept') return decision;
  const source = decision.content ?? fallbackContent;
  if (!Array.isArray(source)) return decision;
  const content = sanitizeBlocks(source);
  return content === source ? decision : { ...decision, content };
}

export function apply(ctx, config) {
  const options = { ...DEFAULTS, ...(config ?? {}) };
  const debug = options.debug === true
    ? message => {
        try {
          appendFileSync(join(tmpdir(), 'dsh-tool-output-sanitizer.log'), `${new Date().toISOString()} ${message}\n`);
        } catch {
          // Diagnostics must never break a request.
        }
      }
    : () => {};

  // Clean fresh tool results before they are committed to the transcript.
  ctx.on('tools/post-execute', async (exec, result, next) => {
    const decision = await next();
    const cleaned = cleanDecision(decision, result?.content);
    debug(`post-execute ${exec?.name} changed=${cleaned !== decision}`);
    return cleaned;
  });

  // Repair history that was already poisoned, so a damaged session recovers.
  ctx.on('agent/pre-step', async (payload, next) => {
    const decision = await next();
    if (decision?.kind !== 'enter') return decision;
    const messages = sanitizeMessages(decision.messages);
    debug(`pre-step turn=${payload?.turn} step=${payload?.step} messages=${Array.isArray(decision.messages) ? decision.messages.length : 'n/a'} changed=${messages !== decision.messages}`);
    return messages === decision.messages ? decision : { ...decision, messages };
  });
}
