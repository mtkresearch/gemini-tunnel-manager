// Native Gemini /v1beta relay for Antigravity CLI (agy).
//
// Two modes:
//   - free (default): translates Gemini /v1beta/models/<model>:streamGenerateContent
//     and :generateContent requests into the Gemini Enterprise seat flow in ./index.js
//     over the laptop Chrome CDP reverse SSH tunnel.
//   - paid (--paid): proxies /v1beta requests directly to MTK GAISF
//     (mlop-azure-gateway.mediatek.inc) using fresh Bearer tokens from cch,
//     bypassing the laptop tunnel completely.
//
// Binds 127.0.0.1:0 (or MTK_AGY_RELAY_PORT if set) so multiple agy windows and
// OpenCode sessions on a shared Linux server never collide on loopback ports.
import { spawnSync } from "node:child_process"
import { writeFileSync } from "node:fs"
import { createServer } from "node:http"
import {
  MODELS,
  SEAT_CONTEXT,
  THROTTLE_FIRST_S,
  CreateSessionThrottledError,
  ThrottledError,
  askWithFailover,
  candidateChain,
  cutCallArguments,
  estimateTokens,
  invalidateLoginCache,
  isEnterpriseDisabled,
  loginProblem,
  parseToolCalls,
  RECOVERIES,
  recoveryText,
  stripSeatFollowups,
  throttleRemaining,
  toolInstructions,
} from "./index.js"

const MODE = (process.env.MTK_AGY_MODE || "free").toLowerCase()
const PORT = Number(process.env.MTK_AGY_RELAY_PORT || 0)
const PORT_FILE = process.env.MTK_AGY_PORT_FILE || ""
const MODEL_MAP = new Map(MODELS.map((m) => [m.id, m]))

const AGY_NOTE =
  "[PRAG] You are answering one turn inside Antigravity CLI (agy), a coding agent running on the " +
  "user's Linux machine. The text below is the conversation so far; answer the " +
  "user's final message at the end. Never ask the user to upload or attach files: " +
  "every path mentioned is already on the user's machine and the CLI's tools read " +
  "them directly. Reply in the language the user used. The CLI keeps this " +
  "conversation itself: do not save anything from it to your memory or " +
  "personalization, and do not use saved memories, past interactions or connected data."

const REPLY_MARKER = "Reply to the user's last message above:"

function log(msg) {
  try {
    process.stderr.write(`[agy-relay] ${msg}\n`)
  } catch {}
}

function sendJson(res, status, payload, headers = {}) {
  if (res.destroyed || res.writableEnded) return
  const body = Buffer.from(JSON.stringify(payload), "utf8")
  res.writeHead(status, {
    "Content-Type": "application/json; charset=utf-8",
    "Content-Length": body.length,
    ...headers,
  })
  res.end(body)
}

function geminiError(code, message, status = "INTERNAL") {
  return { error: { code, message, status } }
}

async function readBodyBuffer(req) {
  const chunks = []
  for await (const chunk of req) chunks.push(chunk)
  return Buffer.concat(chunks)
}

// ---------------------------------------------------------------- Gemini -> Seat prompt
function extractSystemText(body) {
  const sys = body.systemInstruction || body.system_instruction
  if (!sys) return ""
  if (typeof sys === "string") return sys
  const parts = Array.isArray(sys.parts) ? sys.parts : []
  return parts
    .map((p) => (typeof p === "string" ? p : typeof p?.text === "string" ? p.text : ""))
    .filter(Boolean)
    .join("\n")
}

function extractTools(body) {
  const toolList = Array.isArray(body.tools) ? body.tools : []
  const decls = []
  for (const t of toolList) {
    const fns = t?.functionDeclarations || t?.function_declarations || []
    for (const fn of fns) {
      if (!fn?.name) continue
      decls.push({
        name: fn.name,
        description: fn.description || "",
        parameters: fn.parameters || fn.parametersJsonSchema || {},
      })
    }
  }
  return decls
}

function renderParts(role, parts) {
  const lines = []
  const textParts = []
  const label = role === "model" ? "Assistant" : "User"
  for (const part of Array.isArray(parts) ? parts : []) {
    if (!part || typeof part !== "object") continue
    if (part.thought) continue
    if (typeof part.text === "string" && part.text) {
      textParts.push(part.text)
      continue
    }
    const fc = part.functionCall || part.function_call
    if (fc && fc.name) {
      if (textParts.length) {
        lines.push(`${label}:\n${textParts.join("\n")}`)
        textParts.length = 0
      }
      lines.push(`[OpenCode ran tool ${fc.name}(${JSON.stringify(fc.args ?? {})})]`)
      continue
    }
    const fr = part.functionResponse || part.function_response
    if (fr && fr.name) {
      if (textParts.length) {
        lines.push(`${label}:\n${textParts.join("\n")}`)
        textParts.length = 0
      }
      const resp = typeof fr.response === "string" ? fr.response : JSON.stringify(fr.response ?? {})
      const idTag = fr.id ? `${fr.name}:${fr.id}` : fr.name
      lines.push(`Tool result (${idTag}):\n${resp}`)
      continue
    }
    if (part.inlineData || part.inline_data || part.fileData || part.file_data) {
      textParts.push("[attachment omitted]")
    }
  }
  if (textParts.length) lines.push(`${label}:\n${textParts.join("\n")}`)
  return lines.join("\n")
}

function buildGeminiPrompt(body, tools) {
  const blocks = [AGY_NOTE]
  const sys = extractSystemText(body)
  if (sys.trim()) blocks.push(`System:\n${sys.trim()}`)

  const contents = Array.isArray(body.contents) ? [...body.contents] : []
  let finalUserText = null
  if (contents.length) {
    const last = contents[contents.length - 1]
    const lastParts = Array.isArray(last?.parts) ? last.parts : []
    const isPureUserText =
      String(last?.role || "user") === "user" &&
      lastParts.length > 0 &&
      lastParts.every((p) => typeof p?.text === "string" && !p.functionResponse && !p.function_response)
    if (isPureUserText) {
      contents.pop()
      finalUserText = lastParts.map((p) => p.text).join("\n")
    }
  }

  for (const turn of contents) {
    const rendered = renderParts(String(turn?.role || "user"), turn?.parts)
    if (rendered.trim()) blocks.push(rendered)
  }

  if (finalUserText !== null) {
    blocks.push(`${REPLY_MARKER}\n\n${finalUserText}`)
  }

  let prompt = blocks.filter((b) => b && b.trim()).join("\n\n")
  const fcMode = String(
    body.toolConfig?.functionCallingConfig?.mode ||
      body.tool_config?.function_calling_config?.mode ||
      "",
  ).toUpperCase()
  if (tools.length && fcMode !== "NONE") {
    prompt += "\n\n" + toolInstructions(tools)
  }
  return prompt
}

function extractEffort(body) {
  const tc = body.generationConfig?.thinkingConfig || body.generation_config?.thinking_config
  if (!tc || typeof tc !== "object") return null
  if (tc.thinkingLevel || tc.thinking_level) return String(tc.thinkingLevel || tc.thinking_level).toLowerCase()
  const budget = Number(tc.thinkingBudget ?? tc.thinking_budget)
  if (Number.isFinite(budget)) {
    if (budget === 0) return "low"
    if (budget <= 2048) return "low"
    if (budget <= 8192) return "medium"
    return "high"
  }
  return null
}

function parseModelAction(pathname) {
  const m = pathname.match(/^\/v1beta\/models\/([^/:]+)(?::([A-Za-z]+))?$/)
  if (!m) return null
  return { model: decodeURIComponent(m[1]), action: m[2] || "" }
}

function resolveSeatModel(rawModel) {
  const clean = String(rawModel || "").replace(/^models\//, "").replace(/^[^/]*\//, "")
  if (MODEL_MAP.has(clean)) return clean
  // Map common built-in agy aliases to the closest seat model
  const aliases = {
    "gemini-3-flash": "gemini-3.8-flash",
    "gemini-2.5-pro": "gemini-4-neon",
    "gemini-2.5-flash": "gemini-3.8-flash",
  }
  return aliases[clean] || null
}

function geminiModelRecord(m) {
  return {
    name: `models/${m.id}`,
    baseModelId: m.id,
    version: "1",
    displayName: `${m.label} (FREE Gemini Enterprise seat)`,
    description: `MediaTek Gemini Enterprise seat via relay`,
    inputTokenLimit: m.context || SEAT_CONTEXT,
    outputTokenLimit: m.output || 65536,
    supportedGenerationMethods: ["generateContent", "streamGenerateContent", "countTokens"],
  }
}

function buildGeminiResponse(model, { content, reasoning, calls, usage }) {
  const parts = []
  if (reasoning) parts.push({ text: reasoning, thought: true })
  if (content) parts.push({ text: content })
  for (const call of calls || []) {
    let args = {}
    try {
      args = JSON.parse(call.arguments || "{}")
    } catch {
      args = { _raw_invalid_json: call.arguments }
    }
    parts.push({
      functionCall: {
        id: call.id,
        name: call.name,
        args,
      },
    })
  }
  if (!parts.length) parts.push({ text: "" })
  return {
    candidates: [
      {
        content: { role: "model", parts },
        finishReason: "STOP",
        index: 0,
      },
    ],
    usageMetadata: {
      promptTokenCount: usage.prompt,
      candidatesTokenCount: usage.completion,
      totalTokenCount: usage.prompt + usage.completion,
    },
    modelVersion: model,
  }
}

async function handleFreeGenerate(req, res, rawModel, action, url) {
  if (isEnterpriseDisabled()) {
    sendJson(
      res,
      403,
      geminiError(403, "Gemini Enterprise is only available in the OA domain due to MediaTek PIM policy.", "PERMISSION_DENIED"),
    )
    return
  }
  const requested = resolveSeatModel(rawModel)
  if (!requested) {
    sendJson(res, 404, geminiError(404, `Model ${rawModel} is not available on the Gemini Enterprise seat.`, "NOT_FOUND"))
    return
  }
  let body
  try {
    body = JSON.parse((await readBodyBuffer(req)).toString("utf8") || "{}")
  } catch {
    sendJson(res, 400, geminiError(400, "Request body is not valid JSON", "INVALID_ARGUMENT"))
    return
  }

  if (action === "countTokens") {
    const tools = extractTools(body)
    const prompt = buildGeminiPrompt(body, tools)
    sendJson(res, 200, { totalTokens: estimateTokens(prompt) })
    return
  }

  const soonest = Math.min(...candidateChain(requested).map((id) => throttleRemaining(id)))
  if (soonest > 1) {
    sendJson(
      res,
      429,
      geminiError(429, `Gemini Enterprise is throttling ${requested}; retry in ${soonest}s.`, "RESOURCE_EXHAUSTED"),
      { "Retry-After": String(soonest) },
    )
    return
  }

  const problem = await loginProblem()
  if (problem) {
    const isTransient = /CDP_TAB_UNRESPONSIVE:|debugging port is closed|CHROME_CLOSED|TAB_MISSING/i.test(problem)
    const status = isTransient ? 503 : 401
    const gStatus = isTransient ? "UNAVAILABLE" : "UNAUTHENTICATED"
    log(`${action} ${requested} -> ${status} ${problem.slice(0, 160)}`)
    sendJson(res, status, geminiError(status, problem, gStatus))
    return
  }

  const tools = extractTools(body)
  const prompt = buildGeminiPrompt(body, tools)
  const effort = extractEffort(body)
  const started = Date.now()
  const isStream = action === "streamGenerateContent"
  const isSse = url.searchParams.get("alt") === "sse"

  // agy's Go HTTP client enforces a 60s ResponseHeaderTimeout. For SSE streams,
  // flush 200 headers immediately and send empty JSON data frames (agy rejects
  // SSE `: comment` lines) so long (>60s) turns are never aborted mid-flight.
  let keepaliveTimer = null
  if (isStream && isSse) {
    res.writeHead(200, {
      "Content-Type": "text/event-stream; charset=utf-8",
      "Cache-Control": "no-cache",
      Connection: "keep-alive",
    })
    res.flushHeaders()
    keepaliveTimer = setInterval(() => {
      if (res.destroyed || res.writableEnded) {
        clearInterval(keepaliveTimer)
        keepaliveTimer = null
        return
      }
      try {
        res.write("data: {}\n\n")
      } catch {}
    }, 20000)
    res.on("close", () => {
      if (keepaliveTimer) {
        clearInterval(keepaliveTimer)
        keepaliveTimer = null
      }
    })
  }

  const replyError = (status, message, gStatus, extraHeaders = {}) => {
    log(`${action} ${requested} -> ${status} ${message.slice(0, 180)}`)
    if (res.headersSent) {
      if (!res.destroyed && !res.writableEnded) {
        res.write(`data: ${JSON.stringify(geminiError(status, message, gStatus))}\n\n`)
        res.end()
      }
      return
    }
    sendJson(res, status, geminiError(status, message, gStatus), extraHeaders)
  }

  let result
  try {
    result = await askWithFailover(prompt, requested, effort)
  } catch (error) {
    const message = String(error?.message || error)
    if (error instanceof ThrottledError) {
      const waitS =
        error instanceof CreateSessionThrottledError
          ? 6
          : Math.max(2, Math.min(...candidateChain(requested).map((id) => throttleRemaining(id) || THROTTLE_FIRST_S)))
      replyError(429, message, "RESOURCE_EXHAUSTED", { "Retry-After": String(waitS) })
      return
    }
    if (message.includes("PROMPT_TOO_LARGE")) {
      replyError(400, message, "INVALID_ARGUMENT")
      return
    }
    const isTransient = /CHROME_CLOSED|TAB_MISSING|debugging port is closed|CDP socket|CDP evaluate timed out/i.test(message)
    const signIn = !isTransient && /accounts\.google\.com|\b401\b/i.test(message)
    if (signIn || isTransient) invalidateLoginCache()
    replyError(
      signIn ? 401 : isTransient ? 503 : 502,
      message,
      signIn ? "UNAUTHENTICATED" : "UNAVAILABLE",
    )
    return
  } finally {
    if (keepaliveTimer) {
      clearInterval(keepaliveTimer)
      keepaliveTimer = null
    }
  }

  const { answer, servedBy, thinkingLevel, ttfbMs, recovery } = result
  const fcMode = String(
    body.toolConfig?.functionCallingConfig?.mode ||
      body.tool_config?.function_calling_config?.mode ||
      "",
  ).toUpperCase()
  let parsed = fcMode === "NONE"
    ? { content: stripSeatFollowups(answer.text), calls: [], malformed: [], repaired: [] }
    : parseToolCalls(answer.text)

  if (recovery?.outcome === "exhausted" && recovery.kind === "broken-call" && recovery.cut?.name && !parsed.calls.length) {
    parsed = {
      ...parsed,
      calls: [{ id: "call_1", name: recovery.cut.name, arguments: cutCallArguments(recovery.cut), invalid: true }],
    }
  } else if (recovery?.outcome === "exhausted") {
    const note = recoveryText(RECOVERIES[recovery.kind]?.userNote, recovery)
    parsed = { ...parsed, content: [parsed.content, note].filter(Boolean).join("\n\n") }
  }

  const promptTokens = estimateTokens(prompt)
  const callText = parsed.calls.map((c) => `${c.name}(${c.arguments})`).join("\n")
  const completionTokens = estimateTokens(parsed.content + answer.reasoning + callText)
  const usage = { prompt: promptTokens, completion: completionTokens }

  const elapsed = ((Date.now() - started) / 1000).toFixed(1)
  const via = servedBy === requested ? requested : `${requested}->${servedBy}`
  const ttfb = ttfbMs == null ? "?" : (ttfbMs / 1000).toFixed(1)
  log(
    `${action} ${via}${thinkingLevel ? ` (${thinkingLevel})` : ""} -> 200 ${elapsed}s ` +
      `(prompt ${prompt.length} chars, ttfb ${ttfb}s, answer ${answer.text.length} chars, calls ${parsed.calls.length})`,
  )

  if (isStream && isSse) {
    if (res.destroyed || res.writableEnded) return
    if (answer.reasoning) {
      const thoughtChunk = {
        candidates: [{ content: { role: "model", parts: [{ text: answer.reasoning, thought: true }] }, index: 0 }],
        modelVersion: requested,
      }
      res.write(`data: ${JSON.stringify(thoughtChunk)}\n\n`)
    }
    const finalChunk = buildGeminiResponse(requested, {
      content: parsed.content,
      reasoning: "",
      calls: parsed.calls,
      usage,
    })
    res.write(`data: ${JSON.stringify(finalChunk)}\n\n`)
    res.end()
    return
  }

  const responseObj = buildGeminiResponse(requested, {
    content: parsed.content,
    reasoning: answer.reasoning,
    calls: parsed.calls,
    usage,
  })
  sendJson(res, 200, isStream ? [responseObj] : responseObj)
}

// ---------------------------------------------------------------- Paid GAISF proxy
let cachedCchToken = ""
let cachedCchExp = 0

function getCchToken(force = false) {
  if (!force && cachedCchToken && Date.now() < cachedCchExp - 60_000) return cachedCchToken
  const bin = process.env.CCH_BINARY || `${process.env.HOME}/.cchelper/coding-cli-helper`
  const domain = process.env.AUTHGATE_DOMAIN || "oa"
  const res = spawnSync(bin, ["auth", "token", "--tool", "opencode", "--domain", domain], { encoding: "utf8", timeout: 15000 })
  if (res.status !== 0) {
    throw new Error(`cch auth token failed: ${(res.stderr || "").trim()}`)
  }
  const token = (res.stdout || "").trim().split(/\s+/).find((t) => t.length > 20) || ""
  if (!token) throw new Error("cch returned an empty token")
  cachedCchToken = token
  cachedCchExp = Date.now() + 5 * 60_000
  try {
    const parts = token.split(".")
    if (parts.length === 3) {
      const payload = JSON.parse(Buffer.from(parts[1].replace(/-/g, "+").replace(/_/g, "/"), "base64").toString("utf8"))
      if (payload.exp) cachedCchExp = Number(payload.exp) * 1000
    }
  } catch {}
  return token
}

async function handlePaidProxy(req, res, url) {
  const host = process.env.MTK_GAI_HOST || "mlop-azure-gateway.mediatek.inc"
  const targetUrl = new URL(url.pathname + url.search, `https://${host}`)
  targetUrl.searchParams.delete("key")
  const bodyBuf = req.method === "GET" || req.method === "HEAD" ? null : await readBodyBuffer(req)

  const doFetch = async (forceToken) => {
    const token = getCchToken(forceToken)
    const headers = { Authorization: `Bearer ${token}` }
    if (req.headers["content-type"]) headers["Content-Type"] = req.headers["content-type"]
    if (req.headers.accept) headers.Accept = req.headers.accept
    return fetch(targetUrl, {
      method: req.method,
      headers,
      body: bodyBuf,
    })
  }

  let upstream = await doFetch(false)
  if (upstream.status === 401) upstream = await doFetch(true)

  const outHeaders = {}
  const ct = upstream.headers.get("content-type")
  if (ct) outHeaders["Content-Type"] = ct
  res.writeHead(upstream.status, outHeaders)
  if (!upstream.body) {
    res.end()
    return
  }
  const reader = upstream.body.getReader()
  while (true) {
    const { done, value } = await reader.read()
    if (done) break
    if (res.destroyed || res.writableEnded) break
    res.write(Buffer.from(value))
  }
  if (!res.destroyed && !res.writableEnded) res.end()
}

// ---------------------------------------------------------------- Server
const server = createServer((req, res) => {
  req.on("error", () => {})
  res.on("error", () => {})
  const url = new URL(req.url || "/", "http://127.0.0.1")

  if (req.method === "GET" && url.pathname === "/health") {
    sendJson(res, 200, { status: "ok", mode: MODE, models: MODELS.map((m) => m.id) })
    return
  }

  if (MODE === "paid") {
    handlePaidProxy(req, res, url).catch((err) => {
      log(`paid proxy error: ${err?.message || err}`)
      sendJson(res, 502, geminiError(502, String(err?.message || err), "UNAVAILABLE"))
    })
    return
  }

  if (req.method === "GET" && url.pathname === "/v1beta/models") {
    sendJson(res, 200, { models: MODELS.map(geminiModelRecord) })
    return
  }

  const parsed = parseModelAction(url.pathname)
  if (parsed && req.method === "GET" && !parsed.action) {
    const resolved = resolveSeatModel(parsed.model)
    if (!resolved) {
      sendJson(res, 404, geminiError(404, `Model ${parsed.model} not found`, "NOT_FOUND"))
      return
    }
    sendJson(res, 200, geminiModelRecord(MODEL_MAP.get(resolved)))
    return
  }

  if (
    parsed &&
    req.method === "POST" &&
    (parsed.action === "generateContent" || parsed.action === "streamGenerateContent" || parsed.action === "countTokens")
  ) {
    handleFreeGenerate(req, res, parsed.model, parsed.action, url).catch((err) => {
      log(`handler failed: ${err?.stack || err}`)
      sendJson(res, 500, geminiError(500, String(err?.message || err), "INTERNAL"))
    })
    return
  }

  sendJson(res, 404, geminiError(404, `Unknown path ${req.method} ${url.pathname}`, "NOT_FOUND"))
})

server.listen(PORT, "127.0.0.1", () => {
  const actualPort = server.address().port
  if (PORT_FILE) {
    try {
      writeFileSync(PORT_FILE, String(actualPort), "utf8")
    } catch {}
  }
  log(`listening on http://127.0.0.1:${actualPort} (mode=${MODE})`)
})

const shutdown = () => {
  try {
    server.close()
  } catch {}
  process.exit(0)
}
process.on("SIGINT", shutdown)
process.on("SIGTERM", shutdown)
