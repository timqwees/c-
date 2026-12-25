"""Smoke test of the running C# globe bridge. Usage: python3 tests/check_globe.py URL"""
import json
import sys
import urllib.error
import urllib.request

base = sys.argv[1].rstrip("/")
assert base.startswith("http://127.0.0.1:"), "Use the printed loopback address."


def request(path, headers=None, method="GET"):
    req = urllib.request.Request(base + path, headers=headers or {}, method=method)
    try:
        with urllib.request.urlopen(req, timeout=15) as result:
            return result.status, result.read()
    except urllib.error.HTTPError as error:
        return error.code, error.read()


code, page = request("/")
assert code == 200 and b'lang="ru"' in page
assert request("/app.js")[0] == 200
assert request("/state")[0] == 403
assert request("/state", {"X-QTV": "1", "Origin": "https://example.com"})[0] == 403
assert request("/state", {"X-QTV": "1"}, method="POST")[0] == 403
assert request("/missing")[0] == 404
assert request("/buildings?lat=NaN&lon=0", {"X-QTV": "1"})[0] == 400
assert request("/buildings?lat=0&lon=181", {"X-QTV": "1"})[0] == 400
code, raw = request("/state", {"X-QTV": "1"})
assert code == 200
state = json.loads(raw)
required = ["aircraft", "military", "quakes", "events", "satellites",
            "cameras", "fires", "buildings", "points", "lines", "areas"]
assert all(isinstance(state[key], list) for key in required)
assert abs(state["lat"]) <= 85 and abs(state["lon"]) <= 180
assert b"API_KEY" not in raw and b"CLIENT_SECRET" not in raw
print("PASS: HTML, JS, snapshot schema, origin/header/method guards, invalid bounds.")
print("Loaded:", {key: len(state[key]) for key in required})
