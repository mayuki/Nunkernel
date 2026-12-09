#!/usr/bin/env python3
# sp-run.py ROOT QUERY [TIMEOUT_S]: the guest's side of the browser benchmark (run.sh). Serves the Speedometer tree
# ROOT on 127.0.0.1:8123, adds to index.html a script that starts the benchmark once the page is ready and posts its
# metrics back (what Speedometer's own end-to-end test reads through WebDriver), runs headless Chromium on
# index.html?QUERY and prints the results: "[sp] ..." lines, and "[sp] json {...}" with the top-level metrics, which
# table.py reads. Only Python's standard library and Chromium (SP_CHROMIUM, default /usr/bin/chromium); it runs on any
# Linux with them, which gives the reference row of the measurements.
# With SP_UPSTREAM (the address of a published Speedometer, such as https://browserbench.org/Speedometer3.1/), a file
# that ROOT lacks is fetched from there and kept: one run with it on a machine that reaches the site makes ROOT the
# tree of everything a run loads, and the measured runs are served from that (without SP_UPSTREAM).
import http.server, json, os, signal, subprocess, sys, threading, time, urllib.parse, urllib.request

root, query = sys.argv[1], sys.argv[2]
limit = float(sys.argv[3]) if len(sys.argv) > 3 else 7200
PORT = 8123
UPSTREAM = os.environ.get("SP_UPSTREAM")

HOOK = b"""<script type="module">
const post = (path, body) => fetch(path, { method: "POST", body: JSON.stringify(body) });
const ready = () => new Promise((r) => globalThis.benchmarkClient ? r() : addEventListener("SpeedometerReady", () => r(), { once: true }));
addEventListener("error", (e) => post("/__error", { message: String(e.message), source: e.filename, line: e.lineno }));
addEventListener("unhandledrejection", (e) => post("/__error", { message: String(e.reason), stack: e.reason?.stack }));
await ready();
await post("/__ready", { t: performance.now() });
// Speedometer 4 says by an event that it is done. 3.1 has none: there it is the runner's last call to its client.
const client = globalThis.benchmarkClient;
let sent = false;
const done = () => { if (!sent) { sent = true; post("/__result", { t: performance.now(), metrics: JSON.parse(JSON.stringify(client.metrics)) }); } };
addEventListener("SpeedometerDone", done, { once: true });
const last = client.didFinishLastIteration;
if (last) client.didFinishLastIteration = function (...args) { const r = last.apply(this, args); Promise.resolve(r).then(done); return r; };
client.start();
</script>
"""

done = threading.Event()
state = {"result": None, "errors": [], "ready": None}
t0 = time.monotonic()

def log(msg):
    print(f"[sp] {time.monotonic() - t0:8.1f}s {msg}", flush=True)

class Handler(http.server.SimpleHTTPRequestHandler):
    def __init__(self, *a, **k):
        super().__init__(*a, directory=root, **k)

    def log_message(self, *a):
        pass

    def handle(self):
        try:
            super().handle()
        except (BrokenPipeError, ConnectionResetError):
            pass  # the page moved on before a response was written

    def fetch(self):
        """The requested file from SP_UPSTREAM into the tree, if the tree has none."""
        rel = urllib.parse.unquote(self.path.split("?")[0].split("#")[0]).lstrip("/")
        if rel == "" or rel.endswith("/"):
            rel += "index.html"
        top = os.path.abspath(root)
        local = os.path.normpath(os.path.join(top, rel))
        if os.path.exists(local) or not local.startswith(top + os.sep):
            return
        try:
            with urllib.request.urlopen(UPSTREAM.rstrip("/") + "/" + urllib.parse.quote(rel), timeout=120) as r:
                data = r.read()
        except Exception as e:
            log(f"upstream has no {rel}: {e}")
            return
        os.makedirs(os.path.dirname(local), exist_ok=True)
        part = f"{local}.{threading.get_ident()}.part"
        with open(part, "wb") as f:
            f.write(data)
        os.replace(part, local)

    def do_GET(self):
        if UPSTREAM:
            self.fetch()
        if self.path.split("?")[0] in ("/", "/index.html"):
            with open(os.path.join(root, "index.html"), "rb") as f:
                body = f.read().replace(b"</head>", HOOK + b"</head>", 1)
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(body)
            return
        super().do_GET()

    def do_POST(self):
        data = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"null")
        self.send_response(204)
        self.end_headers()
        if self.path == "/__ready":
            state["ready"] = time.monotonic()
            log("page ready, benchmark started")
        elif self.path == "/__error":
            state["errors"].append(data)
            log(f"page error: {data}")
        elif self.path == "/__result":
            state["result"] = data
            done.set()

server = http.server.ThreadingHTTPServer(("127.0.0.1", PORT), Handler)
threading.Thread(target=server.serve_forever, daemon=True).start()

args = [os.environ.get("SP_CHROMIUM", "/usr/bin/chromium"), "--headless", "--no-sandbox", "--disable-dev-shm-usage",
        "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--disable-background-networking",
        "--disable-component-update", "--disable-sync", "--disable-breakpad", "--mute-audio", "--password-store=basic",
        "--disable-background-timer-throttling", "--disable-renderer-backgrounding",
        "--disable-backgrounding-occluded-windows", "--disable-features=Translate,MediaRouter,OptimizationHints",
        "--window-size=1280,900", "--user-data-dir=/tmp/sp-profile",
        f"http://127.0.0.1:{PORT}/index.html?{query}"]
errlog = open("/tmp/sp-chromium.log", "wb")
log("starting chromium: " + query)
proc = subprocess.Popen(args, stdout=errlog, stderr=subprocess.STDOUT, start_new_session=True)

while not done.wait(5):
    if proc.poll() is not None:
        log(f"chromium exited early with {proc.returncode}")
        break
    if time.monotonic() - t0 > limit:
        log("timed out")
        break

end = time.monotonic()
try:
    os.killpg(proc.pid, signal.SIGKILL)
except ProcessLookupError:
    pass
proc.wait()
server.shutdown()

res = state["result"]
if not res:
    errlog.close()
    with open("/tmp/sp-chromium.log", "rb") as f:
        tail = f.read()[-3000:].decode("utf-8", "replace")
    log("no result; chromium output tail:\n" + tail)
    sys.exit(1)

m = res["metrics"]
top = {k: {"mean": v["mean"], "values": v["values"], "unit": v["unit"]} for k, v in m.items() if "/" not in k and not k.startswith("Iteration-")}
startup = (state["ready"] or end) - t0
log(f"done: startup-to-ready {startup:.1f}s, benchmark {end - (state['ready'] or t0):.1f}s, total {end - t0:.1f}s, page errors {len(state['errors'])}")
log(f"Score {m['Score']['mean']:.3f}  Geomean {m['Geomean']['mean']:.1f} ms")
for k, v in top.items():
    if k not in ("Score", "Geomean", "Total"):
        log(f"  {k:48s} {v['mean']:10.1f} {v['unit']}")
print("[sp] json " + json.dumps({"query": query, "startup_s": startup, "total_s": end - t0, "metrics": top}), flush=True)
