// Seat sign-in state via CDP: evaluates the REAL page state on the
// vertexaisearch.cloud.google.com tab. URL-only checks are fooled by cert
// error pages (they keep the target URL).
// Prints: none | cert-err | signin | loading | signed-in
const CDP = `http://127.0.0.1:${process.env.MTK_SEAT_CDP_PORT || 9222}`
const APP_HOST = "vertexaisearch.cloud.google.com"

let targets
try {
  targets = await (await fetch(`${CDP}/json/list`, { signal: AbortSignal.timeout(3000) })).json()
} catch {
  console.log("none"); process.exit(0)
}
const pages = targets.filter((t) => t.type === "page" && (t.url || "").includes(APP_HOST))
if (pages.length === 0) { console.log("none"); process.exit(0) }

const evalJs =
  "JSON.stringify({href: location.href, title: document.title, " +
  "body: ((document.body && document.body.innerText) || '').slice(0, 300), " +
  "signedIn: /(?:^|; )(?:SAPISID|__Secure-1PAPISID)=/.test(document.cookie)})"

let state = "loading"
for (const page of pages) {
  if (!page.webSocketDebuggerUrl) continue
  const ok = await new Promise((resolve) => {
    const ws = new WebSocket(page.webSocketDebuggerUrl)
    const finish = (s) => { try { ws.close() } catch {} resolve(s) }
    const timer = setTimeout(() => finish("loading"), 8000)
    ws.onopen = () => ws.send(JSON.stringify({ id: 1, method: "Runtime.evaluate", params: { expression: evalJs, returnByValue: true } }))
    ws.onmessage = (ev) => {
      const msg = JSON.parse(ev.data)
      if (msg.id !== 1) return
      clearTimeout(timer)
      let info = {}
      try { info = JSON.parse(msg.result?.result?.value || "{}") } catch {}
      const text = `${info.title || ""} ${info.body || ""}`
      if (/Privacy error|Your connection is not private|ERR_CERT/i.test(text)) return finish("cert-err")
      if (String(info.href || "").includes("accounts.google.com")) return finish("signin")
      if (info.signedIn) return finish("signed-in")
      const host = String(info.href || "")
      if (host.startsWith("https://" + APP_HOST)) return finish("loading")
      finish("loading")
    }
    ws.onerror = () => { clearTimeout(timer); resolve("") }
  })
  if (ok) { state = ok; if (ok !== "loading") break }
}
console.log(state)
