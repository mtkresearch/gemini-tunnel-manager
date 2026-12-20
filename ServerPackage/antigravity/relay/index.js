// Gemini Enterprise seat for OpenCode-MTK, relayed by PRAG's own code path.
//
// WHY: this package used to reach the company Gemini Enterprise seat through
// mtk-gemini-gateway.exe, a separately released Rust binary downloaded on first
// use. That gateway's model table did not know Gemini 4 Hydrogen or Carbon, so the
// launcher had to register them as ALIASES of Argon and hope, and a new seat model
// meant waiting for a new binary. This plugin removes both problems: it serves an
// OpenAI-compatible endpoint on 127.0.0.1 from inside the OpenCode process and
// drives the seat's own web app over Chrome DevTools Protocol, so a model list
// change is a one-line edit here and nothing is downloaded.
//
// Measured 2026-11-18 (PRAG's relay, the same in-page flow and the same PC):
// - the seat's own Choose-model menu lists Hydrogen, Carbon, Argon, 3.8/3.7/3.5
//   Flash and 3.1 Pro Preview, and each answers as ITSELF when `modelId` is sent.
// - a trivial prompt costs ~10-26 s; each tool round trip ~9 s.
// - the stream body is JSON objects separated by "\n,\n"; some frames repeat the
//   cumulative text, so only the suffix beyond what is already buffered is new.
// - content parts flagged `thought: true` are the reasoning summary; they are
//   served as `reasoning_content`.
//
// The seat has no function calling, so tools travel as the prompt block protocol
// below and are re-emitted as OpenAI `tool_calls`, which is what OpenCode's agent
// loop consumes.
import { appendFileSync, renameSync, statSync } from "node:fs"
import { createServer } from "node:http"
import { join } from "node:path"

// 8792, not 8791: PRAG's own seat relay prefers 8791 (2026-11-19). When PRAG
// started first, this bind failed and the provider baseURL quietly sent every
// OpenCode request through PRAG's relay, until PRAG exited. A service restart
// cannot free a port another program holds, so the two defaults stay apart.
export const DEFAULT_PORT = 8792
// Served on /health. The launcher compares it with the copy in its own package and
// warns when the window holding the relay port runs another version (a fix here
// loads only in windows started from this package). Bump it with every behavior
// change.
export const RELAY_VERSION = "20261130-usage-headers"
export const PAGE_HOST = "vertexaisearch.cloud.google.com"
// The seat Chrome's DevTools port. 9222 is the Windows default; the Linux
// tunnel seat (laptop/Start_Seat_Tunnel.bat) lands on 9233 because other
// users on a shared server commonly hold 9222.
const CDP_PORT = Number(process.env.MTK_SEAT_CDP_PORT) > 0 ? Number(process.env.MTK_SEAT_CDP_PORT) : 9222

// A background `opencode.exe serve --service` can inherit a corporate HTTP_PROXY
// without the launcher's NO_PROXY, hanging 127.0.0.1:9222 CDP calls.
function ensureLocalNoProxy() {
  for (const key of ["NO_PROXY", "no_proxy"]) {
    const cur = String(process.env[key] || "").trim()
    const items = cur ? cur.split(",").map((s) => s.trim()).filter(Boolean) : []
    for (const host of ["localhost", "127.0.0.1", "::1"]) {
      if (!items.includes(host)) items.push(host)
    }
    process.env[key] = items.join(",")
  }
}
ensureLocalNoProxy()
// The company's Gemini Enterprise app. Override with MTK_GEMINI_CONFIG_ID if the
// app is re-created; the id is the one item here that belongs to the tenant.
const CONFIG_ID = process.env.MTK_GEMINI_CONFIG_ID || "YOUR_CONFIG_ID"
const GEMINI_KEY = "AIzaSyD9imQMsvN72Z2__FTNHdWKoyNaq1q2TI4"
// The WHOLE request (every failover attempt together). The page script enforces it
// itself, so the CDP call never gives up while a seat answer is still on its way.
// Large conversations are slow by nature: measured 2026-11-20, the first byte of an
// answer took 16-24 s at ~1M prompt characters, 49-91 s at 2.5M and 149 s at 3M.
// And an answer that has STARTED can run for minutes: in a real 2-hour Carbon
// session (2026-11-20, prompts 0.6-0.85M chars) steps took 152-454 s, and three
// were cut by the old 600 s total and resent from scratch, 10 minutes lost each.
// So a started answer is bounded by SILENCE (STREAM_IDLE_MS without a byte), and
// the total is a backstop. The launcher's provider headerTimeout (1,800 s) must
// stay above this plus the queue wait, or OpenCode abandons a request the relay
// is still serving.
export const UPSTREAM_TIMEOUT_MS = Number(process.env.MTK_GEMINI_TIMEOUT_MS || 1500000)
export const STREAM_IDLE_MS = Number(process.env.MTK_GEMINI_IDLE_TIMEOUT_MS || 300000)
// Failover is for a model that STALLS, so it bounds only the wait for the first
// byte, and that wait grows with the prompt. It used to bound the whole answer at a
// flat 45 s, which killed healthy long answers on every large conversation.
const FAILOVER_ATTEMPT_TIMEOUT_MS = Number(process.env.MTK_GEMINI_ATTEMPT_TIMEOUT_MS || 45000)
const FIRST_BYTE_MS_PER_MILLION_CHARS = 60000
const WS_CONNECT_TIMEOUT_MS = 5000
const MAX_INFLIGHT = 4
const QUEUE_WAIT_MS = 90000
const LOGIN_OK_TTL_MS = 300000
const PAGE_CACHE_TTL_MS = 300000

// The seat's models, in the order the pickers show them. Every one answered as
// itself when probed on 2026-11-18, and Gemini 4 Neon (first in the seat's own
// menu) on 2026-11-24; `auto` is a router (it answered as 3.5 Flash) so it is not
// offered. `levels` are the thinking levels the seat takes for the model: LOW /
// MEDIUM / HIGH on every Gemini 4 model. Google documents XHIGH for Neon, but the
// seat's StreamAssist enum refuses it by name (400 INVALID_ARGUMENT, 2026-11-24),
// so it is not offered; adding "xhigh" to Neon's levels is the whole change once
// the seat takes it (seatThinkingLevel folds onto each model's top level). `context` is what OpenCode may grow a conversation to on
// this path, not the models' 1,048,576: the seat refuses ~840K o200k tokens with
// PROMPT_TOO_LARGE, and long before that it gets slow and flaky (transient
// "Internal error encountered": 0/87 requests under 1.0M chars, 4/18 at
// 1.5-2.0M, 4/15 above 2.0M, 2026-11-21). The launcher declares the same
// SEAT_CONTEXT, and OpenCode compacts at 85% of it.
// 760000 since 2026-11-23 (was 560000): compaction at ~646K tokens instead of
// ~476K, still ~190K under the PROMPT_TOO_LARGE wall, which itself is served as
// context_length_exceeded so OpenCode compacts instead of failing. That day a
// real Carbon session answered prompts of 0.4-1.04M chars with first bytes of
// 13-51 s. The compaction model must take this whole window (the launcher uses
// a 1M in-house model; qwen3-8-flash-next's 262K overflowed and stopped tasks).
export const SEAT_CONTEXT = 760000
export const MODELS = [
  { id: "gemini-4-neon", label: "Gemini 4 Neon", context: SEAT_CONTEXT, output: 65536, thinking: true },
  { id: "gemini-4-argon", label: "Gemini 4 Argon", context: SEAT_CONTEXT, output: 65536, thinking: true },
  { id: "gemini-4-hydrogen", label: "Gemini 4 Hydrogen", context: SEAT_CONTEXT, output: 65536, thinking: true },
  { id: "gemini-4-carbon", label: "Gemini 4 Carbon", context: SEAT_CONTEXT, output: 65536, thinking: true },
  { id: "gemini-3.8-flash", label: "Gemini 3.8 Flash", context: SEAT_CONTEXT, output: 65536, thinking: false },
  { id: "gemini-3.7-flash", label: "Gemini 3.7 Flash", context: SEAT_CONTEXT, output: 65536, thinking: false },
  { id: "gemini-3.5-flash", label: "Gemini 3.5 Flash", context: SEAT_CONTEXT, output: 65536, thinking: false },
  { id: "gemini-3.1-pro-preview", label: "Gemini 3.1 Pro Preview", context: SEAT_CONTEXT, output: 65536, thinking: false },
]
const MODEL_IDS = new Set(MODELS.map((model) => model.id))
export const SEAT_THINKING_LEVELS = ["low", "medium", "high"]
const THINKING_LEVELS = new Map(
  MODELS.filter((model) => model.thinking).map((model) => [model.id, model.levels || SEAT_THINKING_LEVELS]),
)
export function modelThinkingLevels(model) {
  return THINKING_LEVELS.get(model) || []
}

// Peer failover order per seat model. Gemini 4 Carbon under `high` hits per-user
// burst throttles far more often than Argon or Hydrogen; failing over immediately
// to a healthy peer seat model avoids multi-minute 429 retry stalls in OpenCode.
export const FALLBACK_PEERS = {
  "gemini-4-neon": ["gemini-4-carbon", "gemini-4-argon", "gemini-4-hydrogen", "gemini-3.8-flash"],
  "gemini-4-carbon": ["gemini-4-argon", "gemini-4-hydrogen", "gemini-3.8-flash", "gemini-3.1-pro-preview"],
  "gemini-4-argon": ["gemini-4-hydrogen", "gemini-4-carbon", "gemini-3.8-flash", "gemini-3.1-pro-preview"],
  "gemini-4-hydrogen": ["gemini-4-argon", "gemini-4-carbon", "gemini-3.8-flash", "gemini-3.1-pro-preview"],
  "gemini-3.8-flash": ["gemini-3.7-flash", "gemini-3.5-flash", "gemini-4-hydrogen", "gemini-4-argon"],
  "gemini-3.7-flash": ["gemini-3.8-flash", "gemini-3.5-flash", "gemini-4-hydrogen"],
  "gemini-3.5-flash": ["gemini-3.8-flash", "gemini-3.7-flash", "gemini-4-hydrogen"],
  "gemini-3.1-pro-preview": ["gemini-4-argon", "gemini-4-hydrogen", "gemini-3.8-flash"],
}

export function fallbackEnabled() {
  return !["1", "true", "yes", "on"].includes(String(process.env.MTK_GEMINI_NO_FALLBACK || "").trim().toLowerCase())
}

export function seatThinkingLevel(model, effort) {
  const levels = modelThinkingLevels(model)
  if (!levels.length) return null
  const raw = String(effort || "").trim().toLowerCase()
  // A tier the model lacks folds onto its top (Extra high / Max -> HIGH today),
  // Minimal onto its lowest; the same rule as PRAG's fold_effort_onto_levels().
  let mapped = raw
  if (["xhigh", "max", "ultra"].includes(raw) && !levels.includes(raw)) mapped = levels[levels.length - 1]
  else if (raw === "minimal" && !levels.includes(raw)) mapped = levels[0]
  if (!levels.includes(mapped)) return null
  // Measured 2026-11-19/20: explicit HIGH/MEDIUM on gemini-4-carbon stalls even
  // 1-line turns to 25-155 s and triggers per-account "Service is throttled",
  // whereas adaptive default (null) still emits thought summaries in 10-17 s.
  // Argon and Hydrogen handle explicit HIGH cleanly in 10-34 s.
  if (model === "gemini-4-carbon" && String(process.env.MTK_GEMINI_CARBON_RAW_HIGH || "").trim() !== "1") {
    return mapped === "low" ? "LOW" : null
  }
  return mapped.toUpperCase()
}

export function isEnterpriseDisabled() {
  const flag = String(process.env.MTK_ENTERPRISE_DISABLED || "").trim().toLowerCase()
  if (flag === "1" || flag === "true" || flag === "yes" || flag === "on") return true
  const dom = String(process.env.MTK_ACTIVE_DOMAIN || "").trim().toLowerCase()
  if (dom && dom !== "oa") return true
  return false
}

export function port() {
  const configured = Number(process.env.MTK_GEMINI_RELAY_PORT)
  return Number.isFinite(configured) && configured > 0 ? Math.floor(configured) : DEFAULT_PORT
}

function appUrl() {
  return `https://${PAGE_HOST}/home/cid/${CONFIG_ID}`
}

// ---------------------------------------------------------------- prompt
// The memory rule (last sentence) is load-bearing. The seat keeps per-user SAVED
// MEMORIES: measured 2026-11-19 through PRAG's relay (same in-page flow), "Remember
// this for later: my build tag is KIWI-7731" in one conversation was answered in a
// brand-new one whose prompt never named it, and deleting the seat session did not
// prevent it. With this rule nothing was saved on Gemini 4 Carbon, Argon or Hydrogen
// (5/5). It cannot stop Argon from USING a memory the user saved before: that is
// injected server-side from the account's own personalization setting.
const PRAG_NOTE =
  "[PRAG] You are answering one turn inside OpenCode, a coding agent running on the " +
  "user's own Windows PC. The text below is the conversation so far; answer the " +
  "user's final message at the end. Never ask the user to upload or attach files: " +
  "every path mentioned is already on the user's own PC and OpenCode's tools read " +
  "them directly. Reply in the language the user used. OpenCode keeps this " +
  "conversation itself: do not save anything from it to your memory or " +
  "personalization, and do not use saved memories, past interactions or connected data."
const REPLY_MARKER = "Reply to the user's last message above:"
const LABELS = { user: "User", assistant: "Assistant", system: "System", developer: "System" }

function contentText(content) {
  if (content === null || content === undefined) return ""
  if (typeof content === "string") return content
  if (Array.isArray(content)) {
    const parts = []
    for (const part of content) {
      if (typeof part === "string") parts.push(part)
      else if (part && typeof part === "object") {
        if (part.type === "text" || (part.type === undefined && "text" in part)) parts.push(String(part.text ?? ""))
        else if (part.type === "image_url" || part.type === "image") parts.push("[image omitted]")
      }
    }
    return parts.filter(Boolean).join("\n")
  }
  return String(content)
}

function renderTurn(message) {
  const role = String(message?.role || "user")
  const body = contentText(message?.content)
  const label = role === "tool" ? `Tool result (${message?.tool_call_id || "?"})` : LABELS[role] || role
  const lines = []
  if (body || role !== "assistant") lines.push(`${label}:\n${body}`)
  for (const call of message?.tool_calls || []) {
    const fn = call?.function || {}
    lines.push(`[OpenCode ran tool ${fn.name}(${fn.arguments})]`)
  }
  return lines.join("\n")
}

export function buildPrompt(messages, tools) {
  const list = Array.isArray(messages) ? messages : []
  const systems = list.filter((m) => ["system", "developer"].includes(String(m?.role)))
  const rest = list.filter((m) => !["system", "developer"].includes(String(m?.role))).map((m) => ({ ...m }))
  let final = null
  // Hoist the final turn into the reply slot only when the conversation ends with
  // the user. An agent continuation ends with a tool result, and moving the old
  // question behind it would reorder the turn.
  if (rest.length && String(rest[rest.length - 1]?.role) === "user") final = rest.pop()
  const blocks = [PRAG_NOTE, ...systems.map(renderTurn), ...rest.map(renderTurn)]
  if (final) blocks.push(`${REPLY_MARKER}\n\n${contentText(final.content)}`)
  let text = blocks.filter((block) => block && block.trim()).join("\n\n")
  if (Array.isArray(tools) && tools.length) text += "\n\n" + toolInstructions(tools)
  return text
}

const TOOL_START = "<<<TOOL_CALL>>>"
const TOOL_END = "<<<END_TOOL_CALL>>>"

export function toolInstructions(tools) {
  const lines = ["## Tool protocol", "This turn you can run these tools:"]
  for (const tool of tools || []) {
    const fn = tool?.function || tool || {}
    const name = String(fn.name || "")
    if (!name) continue
    lines.push(`- ${name}: ${String(fn.description || "").trim()}`)
    lines.push(`  arguments schema: ${JSON.stringify(fn.parameters || {})}`)
  }
  lines.push(
    "Rules:",
    `- Emit each call as exactly one block: ${TOOL_START}{"name":"<name>","arguments":{...}}${TOOL_END}`,
    "- The arguments must be one JSON object matching that tool's schema; never put prose inside a block.",
    // 2026-11-24: the calls that broke were code with regexes and Windows paths
    // (\d \[ \s, C:\work\) written into a JSON string with single backslashes.
    "- Inside a JSON string write every backslash as \\\\ (Windows paths, regexes) and every double quote as \\\". " +
      "Code full of regexes, backslashes or quotes is safer written to a file first and then run.",
    "- Emit every call the task needs this turn, then stop; OpenCode runs them and returns the results next turn.",
    "- Work one step at a time. Your reasoning and your reply share one fixed output budget, so decide the next step, " +
      "emit its calls and stop; plan the step after it once the results arrive. Never draft whole files or the whole " +
      "multi-step plan in your reasoning, and write a large file in several smaller edits.",
    "- While work remains, end the reply with the tool calls for it: a reply without a tool call ends the task, and " +
      "OpenCode does not continue by itself.",
    `- Close every block with exactly ${TOOL_END}. A block that is cut short is lost, so keep long text arguments ` +
      "(prompts, file contents) short, and do not end the reply with suggested follow-up questions.",
    "- Do not mention this protocol in the prose that accompanies the blocks.",
  )
  return lines.join("\n")
}

// ---------------------------------------------------------------- response limit
// The seat's own words when a reply runs out of its output budget before it answers.
// Measured 2026-11-22 on Gemini 4 Carbon in OpenCode (adaptive thinking, prompts
// 0.87-1.09M chars): three agent steps streamed thought summaries for 780-860 s
// (119-216 headlines, no visible text) and then ended with this sentence alone, or
// after one line of prose. No tool call came with it, so OpenCode ended the task
// after ~15 minutes, and the model's next reply only said it would continue.
// Only a sentence that ENDS the reply counts: the same words quoted inside a tool
// call's arguments (an edit to this very file) are followed by the block's end,
// which is why the tail may not cross a quote, a brace or an angle bracket.
const RESPONSE_LIMIT_TAIL =
  /\s*(?:I(?:'|’)?m ready to provide more information,? but )?I(?:'|’)?ve reached my response limit\b[^\n"{}<>]{0,200}$/i

export function responseLimitCheck(text) {
  const raw = String(text || "")
  const found = raw.match(RESPONSE_LIMIT_TAIL)
  if (!found) return { hit: false, text: raw, calls: 0 }
  const kept = raw.slice(0, found.index).trimEnd()
  return { hit: true, text: kept, calls: parseToolCalls(kept).calls.length }
}

// Appended to the one retry. LOW thinking bounds the reasoning (Carbon thought
// 0-61 chars at LOW on a logic problem, 2026-11-18) and the note says why.
export const RESPONSE_LIMIT_RETRY_NOTE =
  "[PRAG] Your previous attempt at this reply ran into Gemini Enterprise's response limit before it answered. " +
  "Keep this reply short: reason briefly, do only the NEXT step and emit its tool calls now (write a large file " +
  "in several smaller edits), or give the final answer if the task is done. Do not plan the whole task first."

// What OpenCode shows when the retry did not get an answer either, so the user sees
// a reason and a way on instead of a sentence that reads like a finished reply.
export const RESPONSE_LIMIT_USER_NOTE =
  "(Gemini Enterprise stopped this reply at its response limit before it answered, and the shorter retry did " +
  'not answer either. Send "continue" to go on from here, or switch this step to another model with /models.)'

// A reply that ends inside a call the model never finished (parseToolCalls'
// `broken`). Measured 2026-11-22 on Gemini 4 Carbon: a subagent call whose prompt
// argument ran to ~1,500 characters stopped mid-string, so the reply had no call and
// OpenCode showed the raw block and ended the task. The retry keeps the effort the
// user picked; this is not a reasoning-budget failure.
export const BROKEN_CALL_RETRY_NOTE =
  "[PRAG] Your previous reply stopped in the middle of a tool call: its <<<TOOL_CALL>>> block was not complete. " +
  "Send this step again with every block complete and closed with <<<END_TOOL_CALL>>>. Keep long text arguments " +
  "short (write a long prompt or file in parts), and do not add suggested follow-up questions."

export const BROKEN_CALL_USER_NOTE =
  "(Gemini Enterprise ended this reply in the middle of a tool call, and the retry did not finish it either. " +
  'Send "continue" to try again, or switch this step to another model with /models.)'

// A block whose JSON stayed undecodable after repair AND whose tool name could not be
// read (with a name, OpenCode itself tells the model what was wrong). The note
// quotes the parser's complaint: "continue" without it repeated the same call.
export const MALFORMED_CALL_RETRY_NOTE = (issue) =>
  "[PRAG] Your previous reply's <<<TOOL_CALL>>> block was not valid JSON" +
  (issue?.detail ? ` (${issue.detail})` : "") +
  ", so nothing ran. Send this step again with every block exactly " +
  '{"name":"<tool>","arguments":{...}}: inside a JSON string write every backslash as \\\\ and every quote as \\". ' +
  "For code full of regexes, backslashes or quotes, write it to a file with the write tool first, then run that file."

export const MALFORMED_CALL_USER_NOTE = (issue) =>
  "(Gemini Enterprise sent a tool call that was not valid JSON" +
  (issue?.detail ? ` (${issue.detail})` : "") +
  ', and the retry did not fix it. Send "continue" to try again, or switch this step to another model with /models.)'

// The relay shows OpenCode's past calls to the model as "[OpenCode ran tool name(args)]"
// lines, and Gemini 4 Carbon sometimes WRITES such a line instead of a call (3 replies,
// 2026-11-20 and 11-23; one was `taskkill /F /IM opencode.exe`): nothing runs, the
// reply ends the task. Never executed; the reply is retried with this note.
const FAKE_CALL_LINE = /^\s*\[OpenCode ran tool [\w.:-]+\(.*\)\]\s*$/m
export const FAKE_CALL_RETRY_NOTE =
  "[PRAG] Your previous reply wrote \"[OpenCode ran tool ...]\" lines. Those lines only record calls OpenCode " +
  "already ran; writing one runs nothing. Emit every call you want to run now as a <<<TOOL_CALL>>> block."
export const FAKE_CALL_USER_NOTE =
  '(Gemini Enterprise described tool calls instead of making them, and the retry did not either. Send "continue" ' +
  "to try again, or switch this step to another model with /models.)"

// An answer with no text and no call (1 turn, 2026-11-20): OpenCode shows nothing
// and the task ends.
export const EMPTY_REPLY_RETRY_NOTE =
  "[PRAG] Your previous reply was empty. Answer now: emit the tool calls for the next step, or give the final answer."
export const EMPTY_REPLY_USER_NOTE =
  '(Gemini Enterprise returned an empty reply twice. Send "continue" to try again, or switch this step to another ' +
  "model with /models.)"

// The retry needs a first byte (~40 s at 1M chars) plus a short answer.
const RESPONSE_LIMIT_RETRY_MIN_MS = 120000

// One retry per reply, for every way the seat can end a reply with no usable call.
// `note` and `userNote` take the issue (a string is used as is).
export const RECOVERIES = {
  "response-limit": {
    what: "reached the seat's response limit",
    note: RESPONSE_LIMIT_RETRY_NOTE,
    userNote: RESPONSE_LIMIT_USER_NOTE,
    effort: () => "low",
  },
  "broken-call": {
    what: "stopped inside an unfinished tool call",
    note: BROKEN_CALL_RETRY_NOTE,
    userNote: BROKEN_CALL_USER_NOTE,
    effort: (picked) => picked,
  },
  "malformed-call": {
    what: "sent a tool call that is not valid JSON and names no readable tool",
    note: MALFORMED_CALL_RETRY_NOTE,
    userNote: MALFORMED_CALL_USER_NOTE,
    effort: (picked) => picked,
  },
  "fake-call": {
    what: "wrote [OpenCode ran tool ...] lines instead of calls",
    note: FAKE_CALL_RETRY_NOTE,
    userNote: FAKE_CALL_USER_NOTE,
    effort: (picked) => picked,
  },
  "empty-reply": {
    what: "returned an empty reply",
    note: EMPTY_REPLY_RETRY_NOTE,
    userNote: EMPTY_REPLY_USER_NOTE,
    effort: (picked) => picked,
  },
}

export function recoveryText(value, issue) {
  return typeof value === "function" ? value(issue) : String(value || "")
}

// Why a reply needs the retry, or null. `text` is what to serve if it is not
// retried: the reply minus the seat's sentence, or minus the unfinished block.
export function diagnoseReply(text) {
  const limit = responseLimitCheck(text)
  if (limit.hit) return { kind: "response-limit", text: limit.text, calls: limit.calls }
  const parsed = parseToolCalls(text)
  if (parsed.broken) {
    // With calls left, the raw text is kept: parseToolCalls drops the broken tail again.
    return {
      kind: "broken-call",
      text: parsed.calls.length ? String(text || "") : parsed.content,
      calls: parsed.calls.length,
      ...(parsed.cut?.name ? { cut: parsed.cut } : {}),
    }
  }
  if (parsed.calls.length) return null
  if (parsed.malformed.length) {
    return { kind: "malformed-call", text: parsed.content, calls: 0, detail: parsed.malformed[0].error }
  }
  if (FAKE_CALL_LINE.test(parsed.content)) return { kind: "fake-call", text: parsed.content, calls: 0 }
  if (!parsed.content.trim()) return { kind: "empty-reply", text: "", calls: 0 }
  return null
}

function stripFence(raw) {
  const text = String(raw || "").trim()
  const fenced = text.match(/^```(?:json)?\s*([\s\S]*?)\s*```$/)
  return fenced ? fenced[1].trim() : text
}

// A decoded {name, arguments} payload as the OpenAI wire call, or null.
function callFromPayload(payload, { repairArgs = false } = {}) {
  if (!payload || typeof payload !== "object" || Array.isArray(payload)) return null
  const fn = payload.function && typeof payload.function === "object" ? payload.function : payload
  const name = fn.name
  let args = fn.arguments ?? fn.parameters ?? {}
  if (typeof name !== "string" || !name.trim()) return null
  if (typeof args === "string") {
    const parsed = parseJsonLenient(args, repairArgs)
    if (!parsed.ok) return null
    args = parsed.value
  }
  if (args === null) args = {}
  if (typeof args !== "object" || Array.isArray(args)) return null
  // The OpenAI wire form is a compact JSON string.
  return { name: name.trim(), arguments: JSON.stringify(args) }
}

function decodePayload(raw) {
  const text = stripFence(raw)
  let payload
  try {
    payload = JSON.parse(text)
  } catch {
    const found = text.match(/\{[\s\S]*\}/)
    if (!found) return null
    try {
      payload = JSON.parse(found[0])
    } catch {
      return null
    }
  }
  return callFromPayload(payload)
}

// ---------------------------------------------------------------- JSON repair
// MALFORMED CALLS WERE DROPPED IN SILENCE (2026-11-23/24). A closed block whose JSON
// did not parse was skipped with `broken` left false, so the reply went to OpenCode
// as `stop` with no tool call and the task ended; "continue" produced the same call
// and the same drop, because the model never learned what was wrong. Measured on
// OpenCode-MTK: 12 turns over 11-21..24 (7 on 11-24 alone) stored a 90-220 character
// intro while the seat had answered 1.9-91K characters; the colleague's report was
// two 3.6K-character `execute` calls whose Python regexes (\d, \[, \s) were not
// valid JSON escapes. Models get JSON wrong in a few fixed ways, and each repair
// below keeps what the model wrote:
//   - an escape JSON does not have (\d \s \[ \. \( \$ \x \u12): the backslash was
//     meant literally, as in a regex or a Windows path, so it is doubled; \' is a quote;
//   - a raw newline, tab or other control character inside a string: escaped;
//   - a trailing comma before } or ]: dropped;
//   - closers the model forgot: appended (only for a block that ENDED, see below);
//   - LAST RESORT: a quote inside a string that is not followed by , } ] or : is a
//     literal quote (`"echo "hi""`), and a \" right before one of those ends a string
//     whose last character was a backslash (`"D:\work\"`).
// A call still undecodable after this is never dropped: it is handed to OpenCode
// with its error (or retried when even its name is unreadable), see parseToolCalls.

// The index after the string that `"` at `quote` would close, judged by what follows:
// the end, a closer, a colon (a key), or a comma before the next key or value.
function closesString(src, after) {
  let j = after
  while (j < src.length && /\s/.test(src[j])) j += 1
  if (j >= src.length) return true
  const ch = src[j]
  if (ch === "}" || ch === "]" || ch === ":") return true
  if (ch !== ",") return false
  j += 1
  while (j < src.length && /\s/.test(src[j])) j += 1
  return j >= src.length || /["{}[\]\-0-9tfn]/.test(src[j])
}

// One pass over `text`; null when nothing changed or the text ends inside a string
// (a call cut short, which no repair can complete).
export function repairJson(text, { quotes = false, closeOpen = true } = {}) {
  const src = String(text || "")
  let out = ""
  const stack = []
  let inString = false
  let changed = false
  for (let i = 0; i < src.length; i += 1) {
    const ch = src[i]
    if (inString) {
      if (ch === "\\") {
        const next = src[i + 1]
        if (next === undefined) {
          out += "\\\\"
          changed = true
          continue
        }
        if (next === '"' && quotes && closesString(src, i + 2) && !closesStringLater(src, i + 2)) {
          out += '\\\\"'
          i += 1
          inString = false
          changed = true
          continue
        }
        if ('"\\/bfnrt'.includes(next)) {
          out += ch + next
          i += 1
          continue
        }
        if (next === "u" && /^[0-9a-fA-F]{4}$/.test(src.slice(i + 2, i + 6))) {
          out += src.slice(i, i + 6)
          i += 5
          continue
        }
        if (next === "'") {
          out += "'"
          i += 1
          changed = true
          continue
        }
        out += "\\\\" // a literal backslash; the next character is read on its own
        changed = true
        continue
      }
      if (ch === '"') {
        if (quotes && !closesString(src, i + 1)) {
          out += '\\"'
          changed = true
          continue
        }
        inString = false
        out += ch
        continue
      }
      const code = ch.charCodeAt(0)
      if (code < 0x20) {
        out += code === 10 ? "\\n" : code === 13 ? "\\r" : code === 9 ? "\\t" : "\\u" + code.toString(16).padStart(4, "0")
        changed = true
        continue
      }
      out += ch
      continue
    }
    if (ch === '"') {
      inString = true
      out += ch
      continue
    }
    if (ch === "{" || ch === "[") {
      stack.push(ch === "{" ? "}" : "]")
      out += ch
      continue
    }
    if (ch === "}" || ch === "]") {
      const trimmed = out.replace(/,\s*$/, "")
      if (trimmed !== out) {
        out = trimmed
        changed = true
      }
      if (stack.length && stack[stack.length - 1] !== ch) return null // mismatched: not a typo we can read
      stack.pop()
      out += ch
      if (!stack.length) {
        if (src.slice(i + 1).trim()) changed = true // text after the object: not part of it
        return changed ? out : null
      }
      continue
    }
    out += ch
  }
  if (inString) return null
  if (stack.length && !closeOpen) return null
  const trimmed = out.replace(/,\s*$/, "")
  if (trimmed !== out) changed = true
  out = trimmed
  while (stack.length) {
    out += stack.pop()
    changed = true
  }
  return changed ? out : null
}

// True when the string starting at `from` (inside a string) still has a quote that
// closes it before the next line: then `\"` was an escaped quote, not a path's end.
function closesStringLater(src, from) {
  const stop = Math.min(src.length, from + 2000) // keeps a long one-line argument linear
  for (let j = from; j < stop && src[j] !== "\n"; j += 1) {
    if (src[j] === "\\") {
      j += 1
      continue
    }
    if (src[j] === '"') return closesString(src, j + 1)
  }
  return false
}

function jsonError(text) {
  try {
    JSON.parse(text)
    return null
  } catch (error) {
    return String(error?.message || error)
  }
}

// {ok, value, repair} for `text`, trying the repairs in order when `repair` is set.
function parseJsonLenient(raw, repair = true, { closeOpen = true } = {}) {
  const text = String(raw || "").trim()
  const first = jsonError(text)
  if (first === null) return { ok: true, value: JSON.parse(text), repair: null }
  if (!repair) return { ok: false, error: first }
  for (const [label, options] of [
    ["escapes", { quotes: false, closeOpen }],
    ["quotes", { quotes: true, closeOpen }],
  ]) {
    const fixed = repairJson(text, options)
    if (fixed === null || jsonError(fixed) !== null) continue
    return { ok: true, value: JSON.parse(fixed), repair: label }
  }
  return { ok: false, error: first }
}

// JSON.parse's complaint with the characters around where it gave up, so the model
// (and the log) can see WHAT to fix: "Bad escaped character in JSON at position 57
// (near `findall(r"\d+"`)".
export function describeJsonError(raw) {
  const text = String(raw || "")
  const error = jsonError(text)
  if (error === null) return null
  const at = Number((error.match(/position (\d+)/) || [])[1])
  const near = Number.isFinite(at) ? text.slice(Math.max(0, at - 24), at + 16).replace(/\s+/g, " ") : ""
  return near ? `${error} (near \`${near}\`)` : error
}

// A call read out of a block whose JSON did not decode: the repaired call, or what
// is known about it (`name` when readable, the error, the raw arguments text).
export function salvageCall(body) {
  const text = stripFence(body)
  const brace = text.indexOf("{")
  if (brace < 0) return { call: null, looksLikeCall: false }
  const prefix = text.slice(0, brace).trim()
  const object = text.slice(brace)
  // 1. the whole payload, repaired
  const whole = parseJsonLenient(object, true)
  if (whole.ok) {
    const call = callFromPayload(whole.value, { repairArgs: true })
    if (call) return { call, repair: whole.repair || "arguments" }
    // `name {args}`: the model wrote the tool name before its arguments
    if (/^[A-Za-z_][\w.:-]{0,79}$/.test(prefix.replace(/^["'`]|["'`(:]$/g, "")) && !whole.value?.name) {
      return {
        call: { name: prefix.replace(/^["'`]|["'`(:]$/g, ""), arguments: JSON.stringify(whole.value) },
        repair: whole.repair ? `${whole.repair}+name-outside` : "name-outside",
      }
    }
  }
  // 2. the name and the arguments one by one: the outer object can be what is broken
  const named = object.match(/"name"\s*:\s*"([^"\\\n]{1,80})"/)
  const name = named ? named[1].trim() : null
  // `{"name":"<name>","arguments":{...}}` is the protocol quoted in a report (seen
  // 2026-11-23 in a final answer), not a call: a tool name is an identifier.
  if (name !== null && !/^[A-Za-z_][\w.:-]{0,79}$/.test(name)) return { call: null, looksLikeCall: false, example: true }
  const argsAt = object.search(/"(?:arguments|parameters|input)"\s*:\s*/)
  let argsRaw = object
  if (argsAt >= 0) {
    argsRaw = object.slice(argsAt).replace(/^"(?:arguments|parameters|input)"\s*:\s*/, "")
    // the outer object's own closer, and a "name" key written after the arguments
    argsRaw = argsRaw.replace(/\s*,\s*"name"\s*:\s*"[^"\\\n]{1,80}"\s*\}?\s*$/, "").replace(/\}\s*$/, "").trim()
    const args = parseJsonLenient(argsRaw, true)
    if (name && args.ok && args.value && typeof args.value === "object" && !Array.isArray(args.value)) {
      return { call: { name, arguments: JSON.stringify(args.value) }, repair: `${args.repair || "outer"}+split` }
    }
  }
  const error =
    describeJsonError(object) ||
    (whole.ok ? 'the block names no tool: write {"name":"<tool>","arguments":{...}}' : "the block is not a JSON object")
  return { call: null, looksLikeCall: true, name, error, argsRaw }
}

// What OpenCode receives for a call it cannot run: the arguments text with the
// reason in front. It is not JSON, so OpenCode answers the call with "The tool input
// could not be parsed as JSON, so the call was not executed. Reissue the call with
// valid JSON arguments" plus the first 2,048 characters of this text, and its agent
// loop CONTINUES (core session runner, tool.input-json) -- the model sees exactly
// what it sent and why it failed, instead of the task ending.
export function invalidCallArguments(found) {
  const hint =
    `[MTK relay] These arguments are not valid JSON: ${found.error}. In a JSON string write every backslash ` +
    `as \\\\ and every quote as \\". For code full of regexes, backslashes or quotes, write it to a file with ` +
    "the write tool first, then run that file.\n"
  return hint + String(found.argsRaw ?? "")
}

// A call the reply stopped inside, still cut after the one retry (2026-11-24). It
// used to end the task with BROKEN_CALL_USER_NOTE; handed to OpenCode as an
// unparseable call, the model is told it was cut and the loop goes on. Only the
// first 2,048 characters reach the model (OpenCode's input excerpt), so the note
// comes first and the tail is capped.
export const CUT_CALL_ARGS_MAX = 6000
export function cutCallArguments(cut) {
  const raw = String(cut?.raw ?? "")
  const shown = raw.length > CUT_CALL_ARGS_MAX ? `${raw.slice(0, CUT_CALL_ARGS_MAX)}\n[... ${raw.length - CUT_CALL_ARGS_MAX} more characters]` : raw
  return (
    "[MTK relay] This call was cut off before its JSON ended (the reply stopped inside it), so it did not run. " +
    "Send it again in smaller parts: write a long file or prompt in several calls of a few thousand characters each, " +
    "and close every block with <<<END_TOOL_CALL>>>.\n" +
    shown
  )
}

// The tool name of a call cut mid-JSON, when one was written before the cut.
function cutCallName(raw) {
  const named = String(raw || "").match(/"name"\s*:\s*"([^"\\\n]{1,80})"/)
  return named && /^[A-Za-z_][\w.:-]{0,79}$/.test(named[1].trim()) ? named[1].trim() : null
}

// End markers the model drifts to. Measured 2026-11-20: one Gemini 4 Carbon session
// closed every block with <<<END_CALL>>> in 7 replies over two hours (2-6 calls
// each), so every call in them was lost and OpenCode ended the task.
const TOOL_END_ANY = "<<<\\s*(?:END_TOOL_CALL|END_CALL|END_TOOL|/TOOL_CALL)\\s*>>>"
const CLOSING = new RegExp("^\\s*(?:```)?\\s*" + TOOL_END_ANY)
const LATER_END = new RegExp(TOOL_END_ANY)
// What follows a start marker when the model really began a call, as opposed to
// prose that only names the marker.
const STARTS_PAYLOAD = /^\s*(?:```(?:json)?\s*)?\{/

// The index just past the JSON object that opens at `start`, or -1 when the text
// ends first (a block cut mid-string).
function objectEnd(text, start) {
  let depth = 0
  let inString = false
  let escape = false
  for (let i = start; i < text.length; i += 1) {
    const ch = text[i]
    if (escape) {
      escape = false
      continue
    }
    if (ch === "\\") {
      escape = true
      continue
    }
    if (ch === '"') inString = !inString
    else if (!inString && ch === "{") depth += 1
    else if (!inString && ch === "}") {
      depth -= 1
      if (depth === 0) return i + 1
    }
  }
  return -1
}

// The seat's web app asks its model for follow-up suggestion chips,
// {"questions": [...], "type": "followup"}, sometimes behind a ```suggested_questions
// fence. Seen once in 2,627 OpenCode replies (2026-11-22): Gemini 4 Carbon, writing
// a subagent prompt that mentioned suggested_questions, broke off mid-string,
// emitted the block, and ended the reply. Only a block that ENDS the reply goes.
const FOLLOWUP_FENCE_TAIL = /\s*```[ \t]*(?:[A-Za-z0-9_+-]+[ \t]+)?suggested_questions\b[^`]*```\s*$/

export function stripSeatFollowups(text) {
  const raw = String(text || "")
  const unfenced = raw.replace(FOLLOWUP_FENCE_TAIL, "")
  if (unfenced !== raw) return unfenced.trimEnd()
  let body = raw.trimEnd()
  if (body.endsWith("```")) body = body.slice(0, -3).trimEnd()
  if (!body.endsWith("}")) return raw
  const floor = Math.max(0, body.length - 4000)
  let i = body.lastIndexOf("{")
  while (i >= floor) {
    let value
    try {
      value = JSON.parse(body.slice(i))
    } catch {
      i = i > 0 ? body.lastIndexOf("{", i - 1) : -1
      continue
    }
    if (value && typeof value === "object" && value.type === "followup" && Array.isArray(value.questions)) {
      return body
        .slice(0, i)
        .trimEnd()
        .replace(/(?:```[ \t]*[A-Za-z0-9_+-]*|suggested_questions)$/, "")
        .trimEnd()
    }
    break
  }
  return raw
}

// True when `index` sits inside a `code span` on its line: a marker there is prose
// naming the protocol, never a call (``` fences do not count).
function inInlineCode(text, index) {
  const lineStart = text.lastIndexOf("\n", index - 1) + 1
  return (text.slice(lineStart, index).replaceAll("```", "").match(/`/g) || []).length % 2 === 1
}

// A block is read by its JSON, not by its end marker: the call's object is found
// with a string-aware brace walk, so a marker QUOTED inside the arguments (an edit
// to this very file) does not cut the block, and a misspelled end marker
// (<<<END_CALL>>>) does not lose the call. An unclosed block counts only when the
// reply, or the next block, starts right after its JSON; with more prose after it
// it is an example and stays prose. A marker inside a `code span` is prose.
// `broken` is true when the reply ENDS inside a call's JSON: the call is lost, and
// a reply with no call left would end the OpenCode task.
// A block that ENDED (an end marker, the next block, or a complete object at the
// reply's end) but whose JSON does not decode is never dropped (2026-11-24): it is
// repaired (repairJson), or, when its tool name is readable, handed to OpenCode as a
// call with unparseable arguments so the model is told what was wrong and the agent
// loop goes on (`invalid: true`), or else listed in `malformed` for a retry.
// `repaired` lists the calls a repair recovered, for the log.
export function parseToolCalls(text) {
  const source = stripSeatFollowups(text)
  const calls = []
  const kept = []
  const malformed = []
  const repaired = []
  const push = (call) => calls.push({ ...call, id: `call_${calls.length + 1}` })
  const markersIn = (from, limit) => {
    const found = []
    const pattern = new RegExp(TOOL_END_ANY, "g")
    const region = source.slice(from, limit)
    for (let m = pattern.exec(region); m && found.length < 8; m = pattern.exec(region)) {
      found.push({ start: from + m.index, end: from + m.index + m[0].length })
    }
    return found
  }
  // The first candidate that salvages to a call wins; otherwise the block is malformed.
  // A quoted protocol example (placeholder name) stays in the prose, verbatim.
  const settle = (candidates, failEnd, at) => {
    let first = null
    for (const candidate of candidates) {
      const found = salvageCall(candidate.text)
      if (found.call) {
        push(found.call)
        repaired.push({ name: found.call.name, repair: found.repair })
        return candidate.end
      }
      first ||= found
    }
    if (first?.example) {
      kept.push(source.slice(at, failEnd))
      return failEnd
    }
    if (first?.looksLikeCall) {
      malformed.push({ name: first.name || null, error: first.error })
      if (first.name) push({ name: first.name, arguments: invalidCallArguments(first), invalid: true })
    }
    return failEnd
  }
  let broken = false
  let cut = null
  let index = 0
  while (true) {
    const at = source.indexOf(TOOL_START, index)
    if (at < 0) {
      kept.push(source.slice(index))
      break
    }
    kept.push(source.slice(index, at))
    const bodyStart = at + TOOL_START.length
    const nextStart = source.indexOf(TOOL_START, bodyStart)
    const limit = nextStart >= 0 ? nextStart : source.length
    if (inInlineCode(source, at)) {
      kept.push(TOOL_START)
      index = bodyStart
      continue
    }
    const markers = markersIn(bodyStart, limit)
    const opening = source.slice(bodyStart).match(STARTS_PAYLOAD)
    if (!opening) {
      if (!markers.length) {
        kept.push(TOOL_START) // prose that names the marker
        index = bodyStart
        continue
      }
      // A closed block that does not open with JSON: `bash {"command": ...}` is a
      // call; text with no object in it is dropped, as before.
      index = settle([{ text: source.slice(bodyStart, markers[0].start), end: markers[0].end }], markers[0].end, at)
      continue
    }
    const objectStart = bodyStart + opening[0].length - 1
    const objectStop = objectEnd(source, objectStart)
    const candidates = []
    if (objectStop >= 0) {
      const call = decodePayload(source.slice(objectStart, objectStop))
      const closing = source.slice(objectStop).match(CLOSING)
      const after = objectStop + source.slice(objectStop).match(/^\s*(?:```)?\s*/)[0].length
      const ended = Boolean(closing) || after >= source.length || source.startsWith(TOOL_START, after)
      const end = closing ? objectStop + closing[0].length : after
      if (call && ended) {
        push(call)
        index = end
        continue
      }
      if (!ended && !markers.length) {
        kept.push(source.slice(at, objectStop)) // more prose follows: an example
        index = objectStop
        continue
      }
      // An undecodable object that only closed inside the NEXT block is not this block's.
      if (ended && objectStop <= limit) candidates.push({ text: source.slice(objectStart, objectStop), end })
    }
    // The JSON did not decode, or its object never closed. The block runs to an end
    // marker (a marker QUOTED in the arguments can come first, so every one is
    // tried), else to the next block; a reply that ends inside it is `broken`.
    for (const marker of markers) candidates.push({ text: source.slice(objectStart, marker.start), end: marker.end })
    if (!markers.length && nextStart >= 0) candidates.push({ text: source.slice(objectStart, nextStart), end: nextStart })
    if (!candidates.length) {
      broken = true // the reply stopped inside the call
      cut = { name: cutCallName(source.slice(objectStart)), raw: source.slice(objectStart) }
      break
    }
    const failEnd = markers.length ? markers[markers.length - 1].end : candidates[candidates.length - 1].end
    index = settle(candidates, failEnd, at)
  }
  return { content: kept.join("").replace(/\n{3,}/g, "\n\n").trim(), calls, broken, malformed, repaired, cut }
}

// ---------------------------------------------------------------- frames
// The body is `[ {..}\n,\n{..} ]`; a trailing frame can be cut mid-write, so the
// walk stops at the first object that does not decode instead of failing the turn.
function* frames(raw) {
  let body = String(raw || "").trim()
  if (body.startsWith("[")) body = body.slice(1)
  if (body.endsWith("]")) body = body.slice(0, -1)
  let index = 0
  while (true) {
    const start = body.indexOf("{", index)
    if (start < 0) return
    let depth = 0
    let inString = false
    let escape = false
    let end = -1
    for (let i = start; i < body.length; i += 1) {
      const ch = body[i]
      if (escape) {
        escape = false
        continue
      }
      if (ch === "\\") {
        escape = true
        continue
      }
      if (ch === '"') inString = !inString
      else if (!inString && ch === "{") depth += 1
      else if (!inString && ch === "}") {
        depth -= 1
        if (depth === 0) {
          end = i
          break
        }
      }
    }
    if (end < 0) return
    try {
      yield JSON.parse(body.slice(start, end + 1))
    } catch {
      return
    }
    index = end + 1
  }
}

export function parseFrames(raw) {
  const text = []
  const reasoning = []
  const buffered = new Map()
  let count = 0
  for (const frame of frames(raw)) {
    if (!frame || typeof frame !== "object") continue
    if (frame.error && !frame.streamAssistResponse) {
      const error = frame.error || {}
      const message = `upstream error ${error.code}: ${error.message || JSON.stringify(error)}`
      throw isThrottle(error.code, error.status, error.message) ? new ThrottledError(message) : new RelayError(message)
    }
    const response = frame.streamAssistResponse
    if (!response) continue
    count += 1
    for (const reply of response.answer?.replies || []) {
      const content = reply?.groundedContent?.content
      if (!content || typeof content !== "object") continue
      const piece = content.text
      if (!piece) continue
      const thought = Boolean(content.thought)
      const key = `${reply?.replyId || ""}|${thought}`
      const already = buffered.get(key) || ""
      const addition = piece.startsWith(already) ? piece.slice(already.length) : piece
      if (!addition) continue
      buffered.set(key, already + addition)
      ;(thought ? reasoning : text).push(addition)
    }
  }
  return { text: text.join(""), reasoning: reasoning.join(""), frames: count }
}

// An o200k-sized estimate per character class. The seat's limit is an o200k-sized
// count, not characters (2026-11-21: real transcripts 838K o200k answered and
// 869K refused; code 841K answered and 896K refused), and chars/4 read 0.83x on
// transcripts and 0.53x on Korean. Fitted on real OpenCode/PRAG transcripts,
// source, JSON, logs, Markdown and Korean (0.89-1.05x each); PRAG's relay uses
// the same weights.
export function estimateTokens(text) {
  const s = String(text || "")
  let alpha = 0, digit = 0, space = 0, newline = 0, punct = 0, hangul = 0, other = 0
  for (let i = 0; i < s.length; i += 1) {
    const c = s.charCodeAt(i)
    if (c < 128) {
      if ((c >= 65 && c <= 90) || (c >= 97 && c <= 122)) alpha += 1
      else if (c >= 48 && c <= 57) digit += 1
      else if (c === 10) newline += 1
      else if (c === 32 || c === 9 || c === 13) space += 1
      else punct += 1
    } else if ((c >= 0xac00 && c <= 0xd7a3) || (c >= 0x1100 && c <= 0x11ff) || (c >= 0x3130 && c <= 0x318f)) hangul += 1
    else if (c >= 0xdc00 && c <= 0xdfff) continue // low half of a surrogate pair: one character
    else other += 1
  }
  const estimate = 0.2 * alpha + 0.65 * digit + 0.06 * space + 0.5 * newline + 0.66 * punct + 0.8 * hangul + other
  return s ? Math.max(1, Math.round(estimate)) : 0
}

// ---------------------------------------------------------------- wire
export function sseChunks(id, model, { content, reasoning, toolCalls, finishReason, usage, chunkSize = 200 }) {
  const created = Math.floor(Date.now() / 1000)
  const chunk = (delta, finish = null) => ({
    id,
    object: "chat.completion.chunk",
    created,
    model,
    choices: [{ index: 0, delta, finish_reason: finish }],
  })
  const chunks = [chunk({ role: "assistant", content: "" })]
  for (let i = 0; i < (reasoning || "").length; i += chunkSize) {
    chunks.push(chunk({ reasoning_content: reasoning.slice(i, i + chunkSize) }))
  }
  for (let i = 0; i < (content || "").length; i += chunkSize) {
    chunks.push(chunk({ content: content.slice(i, i + chunkSize) }))
  }
  if (toolCalls && toolCalls.length) {
    chunks.push(
      chunk({
        tool_calls: toolCalls.map((call, index) => ({
          index,
          id: call.id,
          type: "function",
          function: { name: call.name, arguments: call.arguments },
        })),
      }),
    )
  }
  chunks.push(chunk({}, finishReason))
  if (usage) {
    const tail = chunk({}, null)
    tail.choices = []
    tail.usage = usage
    chunks.push(tail)
  }
  return chunks
}

// ---------------------------------------------------------------- CDP
export class RelayError extends Error {}

// Google's own back-pressure on the seat. Seen 2026-11-19 on Gemini 4 Carbon in a
// long OpenCode session: HTTP 200 whose stream body is one frame
// {"error":{"code":500,"message":"Service is throttled. Please try again later."}}.
// An HTTP 429 or RESOURCE_EXHAUSTED says the same thing.
export class ThrottledError extends RelayError {}
export class CreateSessionThrottledError extends ThrottledError {}

// The seat's retryable internal fault, never a throttle, an oversized prompt, a
// sign-in, or the relay's own silence/deadline.
export function isSeatTransient(message) {
  const text = String(message || "")
  if (/PROMPT_TOO_LARGE|throttl|RESOURCE_EXHAUSTED|accounts\.google\.com|\b40[13]\b|went silent|deadline/i.test(text)) return false
  return /upstream error 50[03]\b|returned HTTP 50[03]\b|Internal error encountered/i.test(text)
}

// The connection under a STARTED seat stream died: "the seat stream broke after 1183
// chars in 216 s: TypeError: network error". Measured 2026-11-20..24 on this PC: 107
// of ~900 Carbon requests (logged until 11-23 as "still arriving at the relay
// deadline", the same event), each after ~1,180 characters (the session frame, no
// answer yet) and 191-259 s, i.e. ~3 minutes of silence while the model thought;
// Chrome's own GCM channel failed in the same second, so it is the network under
// Chrome, not the seat. OpenCode retried every one after its own back-off, as a 502
// it showed the user ("Retry due"). The relay now retries it at once in a fresh
// session, twice at most, the second time at LOW thinking (a short think finishes
// before the connection is cut).
export function isStreamBreak(message) {
  const text = String(message || "")
  if (/PROMPT_TOO_LARGE|throttl|RESOURCE_EXHAUSTED|accounts\.google\.com|\b40[13]\b/i.test(text)) return false
  return /seat stream broke|no answer: TypeError|TypeError: (?:network error|Failed to fetch)|net::ERR_|ERR_(?:NETWORK|CONNECTION|INTERNET)/i.test(text)
}
export const STREAM_BREAK_RETRIES = 2
// A retry starts only with room for a slow first byte and a ~3-minute think.
const STREAM_BREAK_RETRY_MIN_MS = 240000

export function isThrottle(code, status, message) {
  return (
    Number(code) === 429 ||
    /RESOURCE_EXHAUSTED/i.test(String(status || "")) ||
    /\bthrottled\b/i.test(String(message || ""))
  )
}

// Short per-model cooldown (8 s -> 16 s -> 30 s max). Previously 30 s -> 60 s ->
// 120 s with no peer failover, which stalled OpenCode for 3.5+ minutes whenever
// Gemini 4 Carbon hit a transient burst limit. While a model cools down, requests
// fail over immediately to a healthy peer model on the seat; a 429 is returned to
// OpenCode only when every allowed candidate is simultaneously throttled.
export const THROTTLE_FIRST_S = Math.max(2, Number(process.env.MTK_GEMINI_THROTTLE_FIRST_S || 8))
export const THROTTLE_MAX_S = Math.max(THROTTLE_FIRST_S, Number(process.env.MTK_GEMINI_THROTTLE_MAX_S || 30))
const throttles = new Map()

export function noteThrottle(model, now = Date.now()) {
  const streak = (throttles.get(model)?.streak || 0) + 1
  const seconds = Math.min(THROTTLE_MAX_S, THROTTLE_FIRST_S * 2 ** (streak - 1))
  throttles.set(model, { until: now + seconds * 1000, streak })
  return seconds
}

export function throttleRemaining(model, now = Date.now()) {
  const entry = throttles.get(model)
  return entry ? Math.max(0, Math.ceil((entry.until - now) / 1000)) : 0
}

export function clearThrottle(model) {
  throttles.delete(model)
}

export function candidateChain(requested, now = Date.now()) {
  const peers = fallbackEnabled() ? (FALLBACK_PEERS[requested] || []).filter((id) => MODEL_IDS.has(id)) : []
  const all = [requested, ...peers.filter((id) => id !== requested)]
  const ready = all.filter((id) => throttleRemaining(id, now) <= 1)
  if (ready.length) return ready
  return [...all].sort((a, b) => throttleRemaining(a, now) - throttleRemaining(b, now))
}

function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms))
}

function localJson(path, { method = "GET", timeout = 5000 } = {}) {
  return fetch(`http://127.0.0.1:${CDP_PORT}${path}`, { method, signal: AbortSignal.timeout(timeout) }).then((r) => r.json())
}

async function pages() {
  try {
    return await localJson("/json/list")
  } catch {
    return null
  }
}

// A Google sign-in URL names the app host in its continue= parameter, so it matches
// too: the tab that is ON the app host wins, and a sign-in tab is picked only when
// there is no other (loginProblem then reports it). With the first match alone, a
// stale sign-in tab beside a working app tab failed every request while the
// launcher, which reads every tab, called the seat signed in.
export function pickPage(list) {
  const tabs = (list || []).filter((page) => page?.type === "page" && (urlHost(page.url) === PAGE_HOST ||
    (urlHost(page.url) === "accounts.google.com" && String(page.url).includes(PAGE_HOST))))
  return tabs.find((page) => urlHost(page.url) === PAGE_HOST) || tabs[0] || null
}

function urlHost(url) {
  try {
    return new URL(String(url)).host
  } catch {
    return ""
  }
}

let cachedPage = null
let cachedPageUntil = 0
let inflightEnsurePage = null

export function invalidatePageCache() {
  cachedPage = null
  cachedPageUntil = 0
}

export async function ensurePage({ force = false } = {}) {
  if (!force && cachedPage && Date.now() < cachedPageUntil) return cachedPage
  if (!force && inflightEnsurePage) return inflightEnsurePage
  const work = ensurePageImpl()
  if (!force) inflightEnsurePage = work
  try { return await work } finally { if (inflightEnsurePage === work) inflightEnsurePage = null }
}

async function ensurePageImpl() {
  const list = await pages()
  if (list === null) {
    invalidatePageCache()
    throw new RelayError("CHROME_CLOSED")
  }
  let page = pickPage(list)
  if (page) {
    cachedPage = page
    cachedPageUntil = Date.now() + PAGE_CACHE_TTL_MS
    return page
  }
  try {
    await localJson(`/json/new?${encodeURIComponent(appUrl())}`, { method: "PUT", timeout: 10000 })
  } catch {
    // Chrome may reject the open; the next /json/list still tells the truth.
  }
  await new Promise((resolve) => setTimeout(resolve, 3000))
  page = pickPage(await pages())
  if (!page) {
    invalidatePageCache()
    throw new RelayError("TAB_MISSING")
  }
  cachedPage = page
  cachedPageUntil = Date.now() + PAGE_CACHE_TTL_MS
  return page
}

// A debugger timeout is not an authentication decision. Recover the read-only probe once.
export function isCdpTabUnresponsive(message) {
  return /CDP evaluate timed out|CDP socket|debugger endpoint|Cannot find context|Execution context was destroyed/i.test(String(message || ""))
}

let recoveringPage = null
export async function recoverHungPage(hungPage) {
  if (recoveringPage) return recoveringPage
  invalidatePageCache()
  const work = (async () => {
    let created
    try { created = await localJson(`/json/new?${encodeURIComponent(appUrl())}`, { method: "PUT", timeout: 10000 }) } catch {}
    // Other windows and PRAG share this Chrome. Never close their targets, and
    // never select the same unresponsive target from a failed replacement.
    if (created?.id && created.id !== hungPage?.id) {
      for (let i = 0; i < 8; i++) {
        const fresh = pickPage(((await pages()) || []).filter(p => p.id === created.id))
        if (fresh?.webSocketDebuggerUrl) {
          cachedPage = fresh
          cachedPageUntil = Date.now() + PAGE_CACHE_TTL_MS
          return fresh
        }
        await sleep(750)
      }
    }
    throw new RelayError("CDP socket: the replacement Gemini tab did not become ready")
  })()
  recoveringPage = work
  try { return await work } finally { if (recoveringPage === work) recoveringPage = null }
}

function evalOnPage(page, expression, timeoutMs) {
  const wsUrl = String(page?.webSocketDebuggerUrl || "")
  if (!wsUrl) return Promise.reject(new RelayError("the Gemini tab named no debugger endpoint"))
  return new Promise((resolve, reject) => {
    let socket
    let settled = false
    const finish = (fn, value) => {
      if (settled) return
      settled = true
      clearTimeout(connectTimer)
      clearTimeout(timer)
      try {
        socket?.close()
      } catch {}
      fn(value)
    }
    const connectTimer = setTimeout(
      () => finish(reject, new RelayError("CDP socket connect timed out")),
      WS_CONNECT_TIMEOUT_MS,
    )
    const timer = setTimeout(
      () => finish(reject, new RelayError("CDP evaluate timed out")),
      Math.max(1000, timeoutMs),
    )
    try {
      socket = new WebSocket(wsUrl)
    } catch (error) {
      finish(reject, new RelayError(`CDP socket failed: ${error?.message || error}`))
      return
    }
    socket.onopen = () => {
      clearTimeout(connectTimer)
      socket.send(
        JSON.stringify({
          id: 1,
          method: "Runtime.evaluate",
          params: { expression, awaitPromise: true, returnByValue: true },
        }),
      )
    }
    socket.onerror = (event) =>
      finish(reject, new RelayError(`CDP socket failed: ${event?.message || "connection error"}`))
    socket.onmessage = (event) => {
      let message
      try {
        message = JSON.parse(typeof event.data === "string" ? event.data : String(event.data))
      } catch {
        return
      }
      if (message?.id !== 1) return
      if (message.error) {
        finish(reject, new RelayError(`CDP ${JSON.stringify(message.error).slice(0, 400)}`))
        return
      }
      const result = message.result || {}
      if (result.exceptionDetails) {
        finish(
          reject,
          new RelayError(`CDP page script failed: ${JSON.stringify(result.exceptionDetails).slice(0, 1200)}`),
        )
        return
      }
      finish(resolve, result.result ? result.result.value : undefined)
    }
    socket.onclose = () => finish(reject, new RelayError("CDP socket closed before the answer"))
  })
}

const SIGN_IN_JS =
  "(() => JSON.stringify({host: location.host, path: location.pathname, signedIn: /(?:^|; )(?:SAPISID|__Secure-1PAPISID)=/.test(document.cookie)}))()"

// What the user can do about it. Only the launcher opens a sign-in window (this
// plugin starts no process), and a sign-in in the user's own Chrome lands in another
// profile: users kept signing in at accounts.google.com there and restarting
// (2026-11-23/24) while the seat's own tab stayed on the sign-in page.
export const SIGN_IN_ADVICE =
  "Start OpenCode-MTK again (Start_OpenCode_MTK.bat): it opens a Chrome window for this sign-in " +
  "and keeps it open until the Gemini Enterprise page is open. Signing in in your own Chrome does not reach the seat."

// {host, path, signedIn} of the seat tab -> why it cannot answer, or null. The host
// is checked FIRST: SAPISID belongs to .google.com and is readable on the sign-in
// page too.
export function signInProblem(info) {
  const host = String(info?.host || "")
  const where = `${host}${String(info?.path || "")}`.slice(0, 120)
  if (host.includes("accounts.google.com")) {
    return `Gemini Enterprise needs its Google sign-in: the seat's Chrome is on the Google sign-in page (${where}). ${SIGN_IN_ADVICE}`
  }
  if (host !== PAGE_HOST) {
    return `Gemini Enterprise is not open in the seat's Chrome (its tab is on ${where || "a blank page"}). ${SIGN_IN_ADVICE}`
  }
  if (!info?.signedIn) return `Gemini Enterprise has no SAPISID cookie on ${host} (accounts.google.com sign-in needed). ${SIGN_IN_ADVICE}`
  return null
}

let loginValidUntil = 0

export function invalidateLoginCache() {
  loginValidUntil = 0
}

export async function loginProblem({ force = false, ensurePageFn = ensurePage, evalFn = evalOnPage, recoverFn = recoverHungPage } = {}) {
  if (!force && Date.now() < loginValidUntil) return null
  let page = null
  try {
    page = await ensurePageFn()
    let raw
    try {
      raw = await evalFn(page, SIGN_IN_JS, 12000)
    } catch (firstErr) {
      const firstMsg = String(firstErr?.message || firstErr)
      if (!isCdpTabUnresponsive(firstMsg)) throw firstErr
      log(`sign-in check tab unresponsive (${firstMsg.slice(0, 120)}); opening a fresh Gemini Enterprise tab`)
      page = await recoverFn(page)
      raw = await evalFn(page, SIGN_IN_JS, 15000)
    }
    const problem = signInProblem(JSON.parse(String(raw || "{}")))
    if (problem) {
      invalidateLoginCache()
      return problem
    }
    loginValidUntil = Date.now() + LOGIN_OK_TTL_MS
    return null
  } catch (error) {
    invalidateLoginCache()
    const message = String(error?.message || error)
    if (message === "CHROME_CLOSED") {
      return "Chrome's debugging port is closed. Start OpenCode-MTK with Start_OpenCode_MTK.bat so it opens the seat's Chrome."
    }
    if (message === "TAB_MISSING") return "The Gemini Enterprise tab is missing from the seat's Chrome."
    if (isCdpTabUnresponsive(message)) {
      return `CDP_TAB_UNRESPONSIVE: Gemini Enterprise Chrome tab did not answer (${message}). Try again or restart OpenCode-MTK.`
    }
    return `Gemini Enterprise could not be checked (https://accounts.google.com): ${message}`
  }
}

// MTK_GEMINI_KEEP_SEAT_SESSIONS=1 keeps each request's seat session in the user's
// Gemini Enterprise history (the behavior before 2026-11-19).
export function keepSeatSessions() {
  return String(process.env.MTK_GEMINI_KEEP_SEAT_SESSIONS || "").trim() === "1"
}

// How long a non-final attempt may wait for its FIRST byte before the next model
// is tried. Once the answer has started it runs to the request deadline.
export function firstByteBudgetMs(promptChars) {
  return FAILOVER_ATTEMPT_TIMEOUT_MS + Math.round((Math.max(0, Number(promptChars) || 0) / 1e6) * FIRST_BYTE_MS_PER_MILLION_CHARS)
}

// The live-captured in-page flow. toolsSpec is deliberately never set: the seat's
// own agentic tools stay off and OpenCode supplies tools as prompt text.
//
// The session is a throwaway: OpenCode resends the whole conversation every time,
// so it is deleted once the answer is read. Kept, every request (every agent step)
// stayed in the user's Gemini Enterprise history for six months -- measured
// 2026-11-19, +1 session per OpenCode request. Not awaited, so the answer is never
// held up by it.
//
// EVERY ATTEMPT GETS ITS OWN SESSION (2026-11-20). A seat session is a
// conversation: a turn that finished is history for the next turn in it, and a
// turn the relay aborted keeps running at Google and finishes too. Measured that
// day on Gemini 4 Carbon: a 2.5M-character turn answered alone, and the same turn
// sent after another 2.5M-character turn in the same session was PROMPT_TOO_LARGE.
// The failover attempts used to share one session, so a 200-390K-token OpenCode
// conversation reached that refusal by its third or fourth attempt, and OpenCode
// compacted it as if it had filled the 1M window (9 times on 2026-11-20).
// widgetCreateSession is not called at all: an assist with session ".../-" opens
// a fresh session and names it in the answer, and the create call is the one the
// seat rate-limits (PRAG, 2026-11-20).
export function buildAttemptPlan(requested, effort, { retryDelayMs = 800, promptChars = 0 } = {}) {
  const chain = candidateChain(requested)
  const firstByteMs = firstByteBudgetMs(promptChars)
  const attempts = chain.map((candidate, idx) => ({
    model: candidate,
    thinkingLevel: seatThinkingLevel(candidate, effort),
    delayMs: 0,
    // null: the final attempt waits for its first byte until the request deadline.
    firstByteMs: idx < chain.length - 1 ? firstByteMs : null,
  }))
  // When peer fallback is disabled (single candidate), allow one brief retry.
  if (attempts.length === 1 && throttleRemaining(requested) <= 1 && retryDelayMs >= 0) {
    attempts[0].firstByteMs = firstByteMs
    attempts.push({ ...attempts[0], delayMs: retryDelayMs, firstByteMs: null })
  }
  return attempts
}

export function upstreamScript(prompt, model, thinkingLevel = null, attemptsOverride = null, budgetMs = UPSTREAM_TIMEOUT_MS) {
  const attempts =
    Array.isArray(attemptsOverride) && attemptsOverride.length
      ? attemptsOverride
      : [{ model, thinkingLevel: thinkingLevel || null, delayMs: 0, firstByteMs: null }]
  // Regex and backslash escapes inside this template literal lose their backslash
  // before the page sees them (a "/projects\/(\d+)/" here was a SyntaxError on
  // 2026-11-20 that failed every seat request); keep the page code free of them.
  return `(async () => {
  const KEY = ${JSON.stringify(GEMINI_KEY)};
  const CONFIG = ${JSON.stringify(CONFIG_ID)};
  const BASE = 'https://discoveryengine.clients6.google.com/v1alpha/locations/global/';
  const ORIGIN = 'https://${PAGE_HOST}';
  const DEFAULT_SESS_PREFIX = 'collections/default_collection/engines/mtk-gemini-enterprise/sessions';
  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
  const cookie = (n) => { const m = document.cookie.match(new RegExp('(?:^|; )' + n + '=([^;]*)')); return m ? m[1] : null; };
  const sha1 = async (s) => [...new Uint8Array(await crypto.subtle.digest('SHA-1', new TextEncoder().encode(s)))].map(b => b.toString(16).padStart(2, '0')).join('');
  const auth = async () => {
    const ts = Math.floor(Date.now() / 1000);
    const parts = [];
    for (const [c, label] of [['SAPISID', 'SAPISIDHASH'], ['__Secure-1PAPISID', 'SAPISID1PHASH'], ['__Secure-3PAPISID', 'SAPISID3PHASH']]) {
      const v = cookie(c); if (v) parts.push(label + ' ' + ts + '_' + await sha1(ts + ' ' + v + ' ' + ORIGIN));
    }
    return parts.join(' ');
  };
  const mkHeaders = async () => ({'content-type': 'application/json', authorization: await auth(), 'x-goog-authuser': '0'});
  const common = {configId: CONFIG, additionalParams: {token: '-', origin: 'ORIGIN_UNSPECIFIED'}};
  const t0 = Date.now();
  const deadline = t0 + ${Math.max(1000, Number(budgetMs) || UPSTREAM_TIMEOUT_MS)};
  const ATTEMPTS = ${JSON.stringify(attempts)};
  const PROMPT = ${JSON.stringify(prompt)};
  const tz = Intl.DateTimeFormat().resolvedOptions().timeZone;
  const throttledModels = [];
  const stalledModels = [];
  let ttfbMs = null;
  const sessionsToClean = new Set();
  let last = {status: 500, text: '', model: ATTEMPTS[0].model, thinkingLevel: ATTEMPTS[0].thinkingLevel};
  try {
    for (let i = 0; i < ATTEMPTS.length; i += 1) {
      const item = ATTEMPTS[i];
      const final = i === ATTEMPTS.length - 1;
      if (item.delayMs > 0) await sleep(item.delayMs);
      const left = deadline - Date.now();
      if (left < 2000) {
        last = {status: 504, text: 'the seat did not answer within the relay deadline', model: item.model, thinkingLevel: item.thinkingLevel};
        break;
      }
      // A fresh session per attempt: an earlier attempt's turn (aborted or not) must
      // never become history for this one.
      const req = {session: (window.__mtkSeatSessionPrefix || DEFAULT_SESS_PREFIX) + '/-', query: {parts: [{text: PROMPT}]}, filter: '', fileIds: [], answerGenerationMode: 'NORMAL',
                   agentsSpec: {}, userMetadata: {timeZone: tz}, assistSkippingMode: 'REQUEST_ASSIST'};
      if (item.model !== 'auto') req.assistGenerationConfig = {modelId: item.model};
      if (item.thinkingLevel) req.generationSpec = {thinkingConfig: {thinkingLevel: item.thinkingLevel}};
      const ac = new AbortController();
      const firstByteMs = !final && Number(item.firstByteMs) > 0 ? Math.min(left, Number(item.firstByteMs)) : left;
      let firstByteTimer = setTimeout(() => ac.abort(), firstByteMs);
      let deadlineTimer = null;
      let idleTimer = null;
      let started = false;
      let idled = false;
      let lastByte = Date.now();
      let firstDataAt = 0;
      const attemptStart = Date.now();
      let r2, text = '';
      try {
        r2 = await fetch(BASE + 'widgetStreamAssist?key=' + KEY, {method: 'POST', credentials: 'include', headers: await mkHeaders(),
          signal: ac.signal, body: JSON.stringify({...common, streamAssistRequest: req})});
        started = true;
        ttfbMs = Date.now() - attemptStart;
        clearTimeout(firstByteTimer);
        deadlineTimer = setTimeout(() => ac.abort(), Math.max(1000, deadline - Date.now()));
        lastByte = Date.now();
        // A started answer ends on SILENCE, not on a total: the seat can stream a
        // long tool call for minutes, and that is progress, not a stall.
        idleTimer = setInterval(() => {
          if (Date.now() - lastByte > ${STREAM_IDLE_MS}) { idled = true; ac.abort(); }
        }, 1000);
        if (r2.body && typeof r2.body.getReader === 'function') {
          const reader = r2.body.getReader();
          const decoder = new TextDecoder();
          while (true) {
            const chunk = await reader.read();
            if (chunk.done) break;
            lastByte = Date.now();
            if (!firstDataAt) firstDataAt = lastByte;
            text += decoder.decode(chunk.value, {stream: true});
          }
          text += decoder.decode();
        } else {
          text = await r2.text();
        }
      } catch (fetchErr) {
        if (!final && (!started || idled)) {
          // Nothing yet, or silence mid-answer: the next model gets a fresh session.
          stalledModels.push(item.model);
          last = {status: 504, text: started ? 'the answer went silent for ' + Math.round(${STREAM_IDLE_MS} / 1000) + ' s after ' + text.length + ' chars'
                                             : 'no first byte within ' + Math.round(firstByteMs / 1000) + ' s',
                  model: item.model, thinkingLevel: item.thinkingLevel};
          continue;
        }
        const took = Math.round((Date.now() - attemptStart) / 1000);
        last = {status: 504, text: !started ? 'no answer: ' + String(fetchErr).slice(0, 200)
                                 : idled ? 'the answer went silent for ' + Math.round(${STREAM_IDLE_MS} / 1000) + ' s after ' + text.length + ' chars (' + took + ' s)'
                                 : Date.now() >= deadline - 2000 ? 'the answer was still arriving at the relay deadline: ' + text.length + ' chars in ' + took + ' s'
                                 : 'the seat stream broke after ' + text.length + ' chars in ' + took + ' s (headers ' + Math.round((ttfbMs || 0) / 1000) +
                                   ' s, first data ' + (firstDataAt ? Math.round((firstDataAt - attemptStart) / 1000) + ' s' : 'none') +
                                   ', silent ' + Math.round((Date.now() - lastByte) / 1000) + ' s before the break): ' + String(fetchErr).slice(0, 160),
                model: item.model, thinkingLevel: item.thinkingLevel};
        break;
      } finally {
        clearTimeout(firstByteTimer);
        if (deadlineTimer) clearTimeout(deadlineTimer);
        if (idleTimer) clearInterval(idleTimer);
      }
      const sessIdx = text.indexOf('"session"');
      if (sessIdx >= 0) {
        const q1 = text.indexOf('"', text.indexOf(':', sessIdx) + 1);
        const q2 = q1 >= 0 ? text.indexOf('"', q1 + 1) : -1;
        const foundSess = q2 > q1 ? text.slice(q1 + 1, q2) : '';
        if (foundSess.includes('/sessions/') && !foundSess.endsWith('/-')) {
          sessionsToClean.add(foundSess);
          window.__mtkSeatSessionPrefix = foundSess.slice(0, foundSess.lastIndexOf('/sessions/') + 9);
        }
      }
      last = {status: r2.status, text, model: item.model, thinkingLevel: item.thinkingLevel};
      const lower = text.includes('"streamAssistResponse"') ? '' : text.toLowerCase();
      const bodyThrottled = Boolean(lower) && (
        lower.includes('throttled') ||
        lower.includes('resource_exhausted') ||
        lower.includes('"code": 429') ||
        lower.includes('"code":429')
      );
      if (r2.status === 429 || bodyThrottled) {
        throttledModels.push(item.model);
        continue;
      }
      break;
    }
  } finally {
    if (${keepSeatSessions() ? "false" : "true"}) {
      for (const name of sessionsToClean) {
        fetch(BASE + 'widgetDeleteSession?key=' + KEY, {method: 'POST', credentials: 'include',
          headers: await mkHeaders(), body: JSON.stringify({...common, deleteSessionRequest: {name}})}).catch(() => {});
      }
    }
  }
  return JSON.stringify({status: last.status, ms: Date.now() - t0, text: last.text, servedBy: last.model, thinkingLevel: last.thinkingLevel, throttledModels, stalledModels, ttfbMs, sessions: sessionsToClean.size});
})()`
}

let inflight = 0
const slotWaiters = []

async function acquireSlot(waitMs = QUEUE_WAIT_MS) {
  if (inflight < MAX_INFLIGHT) {
    inflight += 1
    return
  }
  await new Promise((resolve, reject) => {
    const entry = {
      resolve: () => {
        clearTimeout(entry.timer)
        resolve()
      },
      timer: setTimeout(() => {
        const idx = slotWaiters.indexOf(entry)
        if (idx >= 0) slotWaiters.splice(idx, 1)
        reject(new RelayError("the seat relay is busy; retry in a moment"))
      }, waitMs),
    }
    slotWaiters.push(entry)
  })
}

function releaseSlot() {
  const next = slotWaiters.shift()
  if (next) {
    next.resolve()
    return
  }
  inflight = Math.max(0, inflight - 1)
}

async function runUpstreamAttempts(prompt, attempts, budgetMs = UPSTREAM_TIMEOUT_MS) {
  await acquireSlot()
  try {
    const first = attempts[0] || { model: "gemini-4-argon", thinkingLevel: null }
    const script = upstreamScript(prompt, first.model, first.thinkingLevel, attempts, budgetMs)
    // The page enforces budgetMs itself; the CDP wait only covers the last delete
    // calls and the reply on top of it.
    const timeoutMs = budgetMs + 15000
    let raw
    try {
      const page = await ensurePage()
      raw = await evalOnPage(page, script, timeoutMs)
    } catch (firstErr) {
      if (!/CDP socket|debugger endpoint/i.test(String(firstErr?.message || firstErr))) throw firstErr
      invalidatePageCache()
      const page = await ensurePage({ force: true })
      raw = await evalOnPage(page, script, timeoutMs)
    }
    let payload
    try {
      payload = JSON.parse(String(raw))
    } catch {
      throw new RelayError("the seat's answer was not the expected envelope")
    }
    const throttledModels = Array.isArray(payload.throttledModels) ? payload.throttledModels : []
    for (const m of new Set(throttledModels)) {
      if (m !== payload.servedBy || payload.status !== 200) {
        const held = noteThrottle(m)
        log(`chat ${m} throttled -> holding ${held}s`)
      }
    }
    const stalledModels = Array.isArray(payload.stalledModels) ? payload.stalledModels : []
    for (const m of new Set(stalledModels)) {
      const held = noteThrottle(m)
      log(`chat ${m} sent no first byte in time (prompt ${prompt.length} chars) -> holding ${held}s`)
    }
    if (payload.status !== 200) {
      const stage = payload.stage || "widgetStreamAssist"
      const fullRaw = String(payload.s || payload.text || JSON.stringify(payload))
      const detail = JSON.stringify(payload.s || payload.text || payload).slice(0, 500)
      const ptlTag = /PROMPT_TOO_LARGE/i.test(fullRaw) && !detail.includes("PROMPT_TOO_LARGE") ? " (PROMPT_TOO_LARGE)" : ""
      // 401: the seat no longer accepts this Google session although the tab looked
      // signed in; the launcher's signed probe sees the same 401 at the next start and
      // opens the sign-in window, so say so.
      const advice = payload.status === 401 ? ` ${SIGN_IN_ADVICE}` : ""
      const message = `in-page ${stage} returned HTTP ${payload.status}${ptlTag}: ${detail}${advice}`
      if (payload.status === 401 || payload.status === 403) invalidateLoginCache()
      if (isThrottle(payload.status, detail, fullRaw)) {
        throw stage === "create" ? new CreateSessionThrottledError(message) : new ThrottledError(message)
      }
      throw new RelayError(message)
    }
    const answer = parseFrames(String(payload.text || ""))
    if (payload.servedBy) clearThrottle(payload.servedBy)
    return {
      answer,
      servedBy: payload.servedBy || first.model,
      thinkingLevel: payload.thinkingLevel ?? first.thinkingLevel ?? null,
      ttfbMs: payload.ttfbMs ?? null,
      attempts: 1 + throttledModels.length + stalledModels.length,
    }
  } finally {
    releaseSlot()
  }
}

export async function ask(prompt, model, timeoutMs = UPSTREAM_TIMEOUT_MS, thinkingLevel = null) {
  const result = await runUpstreamAttempts(
    prompt,
    [{ model, thinkingLevel: thinkingLevel || null, delayMs: 0 }],
    timeoutMs,
  )
  return result.answer
}

// The default path: one CDP call per try, and every failover attempt in it opens its
// own session. `runner` is runUpstreamAttempts; the unit test passes a fake.
export async function askSeat(
  prompt,
  requested,
  effort,
  { retryDelayMs = 800, runner = runUpstreamAttempts, budgetMs = UPSTREAM_TIMEOUT_MS } = {},
) {
  const started = Date.now()
  const plan = (text, level) => buildAttemptPlan(requested, level, { retryDelayMs, promptChars: String(text || "").length })
  const left = () => budgetMs - (Date.now() - started)
  let result
  let transientRetried = false
  let breaks = 0
  let totalAttempts = 0
  let level = effort
  for (let first = true; ; first = false) {
    try {
      result = await runner(prompt, plan(prompt, level), first ? budgetMs : left())
      totalAttempts += Math.max(1, Number(result?.attempts || 1))
      break
    } catch (error) {
      totalAttempts += 1
      if (error instanceof ThrottledError) throw error
      const message = String(error?.message || error)
      if (isStreamBreak(message) && breaks < STREAM_BREAK_RETRIES && left() >= STREAM_BREAK_RETRY_MIN_MS) {
        breaks += 1
        if (breaks >= 2 && seatThinkingLevel(requested, "low")) level = "low"
        log(
          `chat ${requested} stream broke (prompt ${prompt.length} chars: ${message.slice(0, 140)}); ` +
            `retry ${breaks}/${STREAM_BREAK_RETRIES} in a new session${level === "low" && level !== effort ? " at LOW" : ""} ` +
            `(${Math.round(left() / 1000)}s left)`,
        )
        continue
      }
      // The seat's own transient fault ("Internal error encountered. Please try
      // again."): 5 of ~45 requests at 1.6-1.8M chars in a long run (2026-11-21),
      // each answered on the next try. Once more, in new sessions, in what is left.
      if (!transientRetried && isSeatTransient(message) && left() >= 60000) {
        transientRetried = true
        log(`chat ${requested} seat internal error; trying once more (${Math.round(left() / 1000)}s left)`)
        continue
      }
      throw error
    }
  }
  if (breaks) log(`chat ${result.servedBy} answered after ${breaks} stream break(s)`)
  const issue = diagnoseReply(result?.answer?.text)
  if (!issue) return { ...result, attempts: Math.max(1, totalAttempts) }
  const spec = RECOVERIES[issue.kind]
  const took = Math.round((Date.now() - started) / 1000)
  const reasoning = String(result.answer.reasoning || "").length
  const trimmed = (from, text) => ({ ...from, answer: { ...from.answer, text } })
  const outcome = (from, found, value) => ({
    ...trimmed(from, found.text),
    attempts: Math.max(1, totalAttempts),
    recovery: {
      kind: found.kind,
      outcome: value,
      ...(found.detail ? { detail: found.detail } : {}),
      // Only an exhausted cut call is forwarded (handleChat); kept calls already ran.
      ...(value === "exhausted" && found.cut ? { cut: found.cut } : {}),
    },
  })
  // Calls that arrived before the cut are progress: run them, drop the rest.
  if (issue.calls) {
    log(`chat ${result.servedBy} ${spec.what} after ${took}s with ${issue.calls} complete tool call(s); keeping them`)
    return outcome(result, issue, "kept-calls")
  }
  if (left() < RESPONSE_LIMIT_RETRY_MIN_MS) {
    log(`chat ${result.servedBy} ${spec.what} after ${took}s (reasoning ${reasoning} chars, no usable call); no time left to retry`)
    return outcome(result, issue, "exhausted")
  }
  const retryLevel = spec.effort(effort)
  log(
    `chat ${result.servedBy} ${spec.what} after ${took}s (reasoning ${reasoning} chars, no usable call` +
      `${issue.detail ? `: ${issue.detail.slice(0, 160)}` : ""}); ` +
      `retrying once${retryLevel === "low" ? " at LOW" : ""} with a note (${Math.round(left() / 1000)}s left)`,
  )
  const retryPrompt = `${prompt}\n\n${recoveryText(spec.note, issue)}`
  let retry
  try {
    retry = await runner(retryPrompt, plan(retryPrompt, retryLevel), left())
    totalAttempts += Math.max(1, Number(retry?.attempts || 1))
  } catch (error) {
    totalAttempts += 1
    // A throttle is OpenCode's to wait out (429 + Retry-After); anything else keeps
    // the first reply and says what happened.
    if (error instanceof ThrottledError) throw error
    log(`chat ${requested} ${issue.kind} retry failed: ${String(error?.message || error).slice(0, 160)}`)
    return outcome(result, issue, "exhausted")
  }
  const again = diagnoseReply(retry?.answer?.text)
  if (!again) return { ...retry, attempts: Math.max(1, totalAttempts), recovery: { kind: issue.kind, outcome: "retried" } }
  if (again.calls) return outcome(retry, again, "kept-calls")
  log(`chat ${retry.servedBy} ${RECOVERIES[again.kind].what} again on the retry`)
  return outcome(retry, { ...again, text: again.text || issue.text }, "exhausted")
}

export async function askWithFailover(prompt, requested, effort, { askFn = null, retryDelayMs = 800 } = {}) {
  if (!askFn) return askSeat(prompt, requested, effort, { retryDelayMs })
  const attempts = buildAttemptPlan(requested, effort, { retryDelayMs, promptChars: String(prompt || "").length })
  // Testable JS-level path when a custom askFn mock is injected.
  let lastThrottle = null
  for (let idx = 0; idx < attempts.length; idx += 1) {
    const item = attempts[idx]
    if (item.delayMs > 0) await sleep(item.delayMs)
    try {
      const answer = await askFn(prompt, item.model, UPSTREAM_TIMEOUT_MS, item.thinkingLevel)
      clearThrottle(item.model)
      return { answer, servedBy: item.model, thinkingLevel: item.thinkingLevel }
    } catch (error) {
      if (!(error instanceof ThrottledError)) throw error
      lastThrottle = error
      if (error instanceof CreateSessionThrottledError) throw error
      const nextSameModel = attempts[idx + 1]?.model === item.model
      if (!nextSameModel) {
        const held = noteThrottle(item.model)
        const nextModel = attempts[idx + 1]?.model
        log(
          nextModel
            ? `chat ${item.model} throttled -> holding ${held}s, failing over immediately to ${nextModel}`
            : `chat ${item.model} throttled -> holding ${held}s (no healthy fallback left)`,
        )
      }
    }
  }
  throw lastThrottle || new ThrottledError(`all candidates for ${requested} are throttled`)
}

// ---------------------------------------------------------------- http
function json(res, status, payload, headers = {}) {
  if (res.destroyed || res.writableEnded) return
  const body = Buffer.from(JSON.stringify(payload), "utf8")
  res.writeHead(status, { "Content-Type": "application/json; charset=utf-8", "Content-Length": body.length, ...headers })
  res.end(body)
}

function errorBody(message, type, code) {
  return { error: { message, type, ...(code ? { code } : {}) } }
}

// A 429 with Retry-After is what makes OpenCode classify the failure as a rate
// limit and wait that long; a 5xx is retried after 2-10 s whatever it says.
function throttledReply(res, model, seconds) {
  const message =
    `Gemini Enterprise is throttling ${model} (and peer fallback models) for this account ("Service is throttled"). ` +
    `The relay waits ${seconds}s before retrying.`
  json(res, 429, errorBody(message, "rate_limit_error", "rate_limit_exceeded"), { "Retry-After": String(seconds) })
}

async function readBody(req) {
  const chunks = []
  for await (const chunk of req) chunks.push(chunk)
  return Buffer.concat(chunks).toString("utf8")
}

async function handleChat(req, res) {
  if (isEnterpriseDisabled()) {
    json(res, 403, errorBody("Gemini Enterprise is only available in the OA domain due to MediaTek PIM policy. Use MTK in-house or GAISF models on this domain.", "permission_error", "oa_domain_only"))
    return
  }
  let body
  try {
    body = JSON.parse((await readBody(req)) || "{}")
  } catch {
    json(res, 400, errorBody("request body is not a JSON object", "invalid_request_error"))
    return
  }
  const requested = String(body.model || "").replace(/^[^/]*\//, "")
  if (!MODEL_IDS.has(requested)) {
    json(res, 400, errorBody(`model id: ${body.model} is invalid`, "invalid_request_error", "invalid_model"))
    return
  }
  // Refuse up front only when EVERY allowed candidate (primary + fallbacks) is cooling down.
  const soonest = Math.min(...candidateChain(requested).map((id) => throttleRemaining(id)))
  if (soonest > 1) {
    log(`chat ${requested} -> 429 all candidates cooling down (${soonest}s)`)
    throttledReply(res, requested, soonest)
    return
  }
  const problem = await loginProblem()
  if (problem) {
    if (problem.startsWith("CDP_TAB_UNRESPONSIVE:")) {
      log(`chat ${requested} -> 502 ${problem}`)
      json(res, 502, errorBody(problem.replace(/^CDP_TAB_UNRESPONSIVE:\s*/, ""), "server_error", "cdp_tab_unresponsive"))
      return
    }
    log(`chat ${requested} -> 401 ${problem}`)
    json(res, 401, errorBody(problem, "authentication_error", "sign_in_required"))
    return
  }
  const tools = Array.isArray(body.tools) ? body.tools : []
  const prompt = buildPrompt(body.messages || [], tools)
  const effort = body.reasoning_effort ?? body.reasoningEffort ?? null
  const started = Date.now()
  let result
  try {
    result = await askWithFailover(prompt, requested, effort)
  } catch (error) {
    const message = String(error?.message || error)
    if (error instanceof ThrottledError) {
      const waitSeconds =
        error instanceof CreateSessionThrottledError
          ? 6
          : Math.max(2, Math.min(...candidateChain(requested).map((id) => throttleRemaining(id) || THROTTLE_FIRST_S)))
      log(`chat ${requested} -> 429 ${message.slice(0, 120)}; holding ${waitSeconds}s`)
      throttledReply(res, requested, waitSeconds)
      return
    }
    if (message.includes("PROMPT_TOO_LARGE")) {
      log(`chat ${requested} -> 400 context_length_exceeded (prompt ${prompt.length} chars)`)
      json(res, 400, errorBody(message, "invalid_request_error", "context_length_exceeded"))
      return
    }
    const signIn = /accounts\.google\.com|\b401\b|CHROME_CLOSED|TAB_MISSING/i.test(message)
    if (signIn) invalidateLoginCache()
    log(`chat ${requested} -> ${signIn ? 401 : 502} (prompt ${prompt.length} chars) ${message.slice(0, 200)}`)
    json(
      res,
      signIn ? 401 : 502,
      errorBody(message, signIn ? "authentication_error" : "server_error", signIn ? "sign_in_required" : undefined),
    )
    return
  }
  const { answer, servedBy, thinkingLevel, ttfbMs, recovery, attempts } = result
  let parsed = parseToolCalls(answer.text)
  if (String(body.tool_choice || "") === "none") {
    parsed = { content: stripSeatFollowups(answer.text), calls: [], malformed: [], repaired: [] }
  }
  if (recovery?.outcome === "exhausted" && recovery.kind === "broken-call" && recovery.cut?.name && !parsed.calls.length) {
    // Cut again on the retry: OpenCode answers this unparseable call and its loop
    // goes on, instead of the task ending on BROKEN_CALL_USER_NOTE.
    parsed = {
      ...parsed,
      calls: [{ id: "call_1", name: recovery.cut.name, arguments: cutCallArguments(recovery.cut), invalid: true }],
    }
    log(`chat ${servedBy} ${recovery.cut.name} call still cut after the retry; handed to OpenCode as an invalid call`)
  } else if (recovery?.outcome === "exhausted") {
    const note = recoveryText(RECOVERIES[recovery.kind]?.userNote, recovery)
    parsed = { ...parsed, content: [parsed.content, note].filter(Boolean).join("\n\n") }
  }
  for (const item of parsed.repaired || []) log(`chat ${servedBy} repaired a ${item.name} call (${item.repair})`)
  for (const item of parsed.malformed || []) {
    log(
      `chat ${servedBy} tool call ${item.name || "<no name>"} is not valid JSON: ${String(item.error).slice(0, 200)}` +
        (item.name ? "; handed to OpenCode as an invalid call so the model sees the error" : ""),
    )
  }
  if (recovery || parsed.malformed?.length || parsed.repaired?.length) {
    const recorded = recovery?.cut ? { ...recovery, cut: { name: recovery.cut.name, raw: capText(recovery.cut.raw, 8000) } } : recovery
    noteIssue({ model: servedBy, recovery: recorded, malformed: parsed.malformed, repaired: parsed.repaired, answer: answer.text })
  }
  const finish = parsed.calls.length ? "tool_calls" : "stop"
  const promptTokens = estimateTokens(prompt)
  const callText = parsed.calls.map((c) => `${c.name}(${c.arguments})`).join("\n")
  const completionTokens = estimateTokens(parsed.content + answer.reasoning + callText)
  const usage = {
    prompt_tokens: promptTokens,
    completion_tokens: completionTokens,
    total_tokens: promptTokens + completionTokens,
  }
  const id = `chatcmpl-${crypto.randomUUID().replace(/-/g, "").slice(0, 16)}`
  const elapsed = ((Date.now() - started) / 1000).toFixed(1)
  const via = servedBy === requested ? requested : `${requested}->${servedBy}`
  const levelTag = thinkingLevel ? ` (${thinkingLevel})` : ""
  const ttfb = ttfbMs == null ? "?" : (ttfbMs / 1000).toFixed(1)
  const limitTag = recovery ? ` [${recovery.kind}: ${recovery.outcome}]` : ""
  log(
    `chat ${via}${levelTag} -> 200 ${finish} ${elapsed}s (prompt ${prompt.length} chars, first byte ${ttfb}s, ` +
      `answer ${answer.text.length} chars, reasoning ${String(answer.reasoning || "").length} chars)${limitTag}`,
  )
  const extraHeaders = { "X-MTK-Relay-Attempts": String(Math.max(1, Number(attempts || 1))), ...(servedBy !== requested ? { "X-MTK-Relay-Model": servedBy } : {}) }
  if (!body.stream) {
    json(
      res,
      200,
      {
        id,
        object: "chat.completion",
        created: Math.floor(Date.now() / 1000),
        model: requested,
        choices: [
          {
            index: 0,
            message: {
              role: "assistant",
              content: parsed.content,
              ...(answer.reasoning ? { reasoning_content: answer.reasoning } : {}),
              ...(parsed.calls.length
                ? {
                    tool_calls: parsed.calls.map((call) => ({
                      id: call.id,
                      type: "function",
                      function: { name: call.name, arguments: call.arguments },
                    })),
                  }
                : {}),
            },
            finish_reason: finish,
          },
        ],
        usage,
      },
      extraHeaders,
    )
    return
  }
  const includeUsage = Boolean(body.stream_options?.include_usage)
  res.writeHead(200, { "Content-Type": "text/event-stream; charset=utf-8", "Cache-Control": "no-cache", ...extraHeaders })
  for (const chunk of sseChunks(id, requested, {
    content: parsed.content,
    reasoning: answer.reasoning,
    toolCalls: parsed.calls,
    finishReason: finish,
    usage: includeUsage ? usage : null,
  })) {
    if (res.destroyed || res.writableEnded) return
    res.write(`data: ${JSON.stringify(chunk)}\n\n`)
  }
  if (!res.destroyed && !res.writableEnded) {
    res.write("data: [DONE]\n\n")
    res.end()
  }
}

// OpenCode keeps plugin stdout for the TUI, and the background service's stderr
// is not kept anywhere, so the relay also appends to a small file (one rotation at
// 1 MB). MTK_GEMINI_RELAY_LOG names another file; "0" turns it off.
const LOG_FILE = (() => {
  const configured = String(process.env.MTK_GEMINI_RELAY_LOG || "").trim()
  if (configured === "0") return ""
  if (configured) return configured
  return process.env.LOCALAPPDATA ? join(process.env.LOCALAPPDATA, "OpenCode-MTK", "gemini-relay.log") : ""
})()

// A background server's stderr can be a closed pipe: the write then fails LATER, as
// an 'error' event, which a try/catch never sees -- the 20261123 service logged an
// unhandled "EPIPE: broken pipe, write" the moment the relay announced its port.
let stderrGuarded = false

function log(line) {
  try {
    if (!stderrGuarded) {
      stderrGuarded = true
      process.stderr.on?.("error", () => {})
    }
    process.stderr.write(`[gemini-relay] ${line}\n`)
  } catch {}
  if (!LOG_FILE) return
  try {
    try {
      if (statSync(LOG_FILE).size > 1_000_000) renameSync(LOG_FILE, `${LOG_FILE}.1`)
    } catch {}
    appendFileSync(LOG_FILE, `${new Date().toISOString()} ${line}\n`)
  } catch {}
}

// Replies the relay had to repair, hand back or retry, raw, for /get_log: the reply
// a malformed call came in is otherwise lost (OpenCode stores only what was served).
// Local only; each answer capped at 32K characters, one rotation at 2 MB.
const ISSUE_FILE = LOG_FILE ? join(LOG_FILE.replace(/[\\/][^\\/]*$/, ""), "relay-issues.jsonl") : ""

function capText(text, max = 32000) {
  const s = String(text || "")
  return s.length <= max ? s : `${s.slice(0, max / 2)}\n[... ${s.length - max} characters cut ...]\n${s.slice(-max / 2)}`
}

function noteIssue(entry) {
  if (!ISSUE_FILE) return
  try {
    try {
      if (statSync(ISSUE_FILE).size > 2_000_000) renameSync(ISSUE_FILE, `${ISSUE_FILE}.1`)
    } catch {}
    appendFileSync(ISSUE_FILE, JSON.stringify({ time: new Date().toISOString(), ...entry, answer: capText(entry.answer) }) + "\n")
  } catch {}
}

const GLOBAL_RELAY_KEY = "__mtkGeminiRelayState"

function dispatchRequest(req, res) {
  req.on("error", () => {})
  res.on("error", () => {})
  const url = new URL(req.url || "/", "http://127.0.0.1")
  if (req.method === "GET" && url.pathname === "/health") {
    const activeThrottles = {}
    for (const id of MODEL_IDS) {
      const rem = throttleRemaining(id)
      if (rem > 0) activeThrottles[id] = rem
    }
    json(res, 200, {
      status: "ok",
      backend: "gemini",
      version: RELAY_VERSION,
      fallback: fallbackEnabled(),
      inflight,
      queued: slotWaiters.length,
      throttles: activeThrottles,
      models: [...MODEL_IDS],
    })
    return
  }
  if (req.method === "GET" && (url.pathname === "/v1/models" || url.pathname === "/models")) {
    json(res, 200, {
      object: "list",
      data: MODELS.map((model) => ({
        id: model.id,
        object: "model",
        owned_by: "google",
        display_name: model.label,
        context_window: model.context,
      })),
    })
    return
  }
  if (req.method === "POST" && url.pathname === "/v1/chat/completions") {
    handleChat(req, res).catch((error) => {
      log(`handler failed: ${error?.stack || error}`)
      try {
        json(res, 500, errorBody(`relay error: ${error?.message || error}`, "server_error"))
      } catch {}
    })
    return
  }
  json(res, 404, errorBody(`unknown path ${url.pathname}`, "invalid_request_error"))
}

// THE PORT IS TAKEN OVER, NOT LOST (2026-11-24). Every OpenCode window runs its own
// server and loads this plugin, and only the first one can bind the port; the
// others' providers point at the same port, so they are served by that window. When
// it closed, every other window's seat requests failed with ECONNREFUSED until a
// restart, because a failed bind was never tried again. Now a process that could
// not bind tries again every REBIND_MS and takes the port within seconds of the
// holder exiting; a request in that gap is a connection error OpenCode retries.
export const REBIND_MS = Math.max(200, Number(process.env.MTK_GEMINI_RELAY_REBIND_MS || 5000))

function bindRelay(state) {
  const srv = createServer((req, res) => state.dispatch(req, res))
  srv.on("error", (error) => {
    if (error?.code !== "EADDRINUSE") {
      log(`server error: ${error?.message || error}`)
      return
    }
    if (state.server === srv) state.server = null
    if (!state.waiting) {
      log(
        `port ${port()} is already in use (another OpenCode window, or another program); this window's requests ` +
          `go to it, and this relay takes the port over when it is free (retry every ${Math.round(REBIND_MS / 1000)} s)`,
      )
    }
    state.waiting = true
    if (state.stopped) return
    clearTimeout(state.retry)
    state.retry = setTimeout(() => {
      state.retry = null
      if (!state.server && !state.stopped) bindRelay(state)
    }, REBIND_MS)
    state.retry.unref?.()
  })
  state.server = srv
  srv.listen(port(), "127.0.0.1", () => {
    log(`listening on http://127.0.0.1:${port()}/v1${state.waiting ? " (took the port over)" : ""}`)
    state.waiting = false
  })
}

export function startRelay() {
  const state = (globalThis[GLOBAL_RELAY_KEY] ||= { server: null, dispatch: dispatchRequest, retry: null, waiting: false, stopped: false })
  state.dispatch = dispatchRequest
  state.stopped = false
  if (state.server) return state.server.address()?.port ?? port()
  if (!state.retry) bindRelay(state)
  return port()
}

export function stopRelay() {
  const state = globalThis[GLOBAL_RELAY_KEY]
  if (!state) return false
  state.stopped = true
  clearTimeout(state.retry)
  state.retry = null
  if (!state.server) return false
  state.server.close()
  state.server = null
  return true
}

export default {
  id: "gemini-relay",
  setup: async () => {
    if (isEnterpriseDisabled()) {
      log("enterprise seat relay disabled on non-OA domain (PIM policy)")
      return
    }
    // Cheap: binds a port and nothing else. Chrome and the seat are touched only
    // when a chat request arrives.
    try {
      startRelay()
    } catch (error) {
      log(`could not start: ${error?.message || error}`)
    }
  },
}

if (import.meta.main && /gemini-relay[\/]index.js$/i.test(String(process.argv[1] || ""))) {
  startRelay()
  log(`standalone; models: ${[...MODEL_IDS].join(", ")}`)
}
