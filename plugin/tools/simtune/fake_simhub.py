"""Stateful fake of SimHub's /api/Motion endpoints used by the tune (for tools/simtune/run.sh)."""
import http.server, json, sys, urllib.parse
prof = json.load(open(sys.argv[1])); port = int(sys.argv[2]); log = open(sys.argv[3], 'a')
def effects():
    for c in prof["EffectsCollections"]:
        for e in c["Effects"]: yield e
class H(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        p = urllib.parse.unquote(self.path).split('/api/Motion/')[-1].split('/')
        log.write('/'.join(p) + "\n"); log.flush()
        if p[0] == 'ProfileDetails': body = json.dumps(prof)
        elif p[0] == 'SetEffectIsolated':
            for e in effects():
                if e["EffectInstanceId"] == p[1]: e["IsIsolated"] = p[2] == 'true'
            body = '{"Result":true}'
        elif p[0] == 'DisableAllEffectIsolations':
            for e in effects(): e["IsIsolated"] = False
            body = '{"Result":true}'
        elif p[0] == 'SetEffectMotionStrength':
            for e in effects():
                if e["EffectInstanceId"] == p[1]:
                    for r in e["ScalingRanges"]:
                        if r["Id"] == p[2]: r["MotionStrength"] = float(p[3])
            body = '{"Result":true}'
        else: body = '{"Result":true}'
        b = body.encode(); self.send_response(200); self.send_header('Content-Length', str(len(b))); self.end_headers(); self.wfile.write(b)
    def log_message(self, *a): pass
http.server.HTTPServer(('127.0.0.1', port), H).serve_forever()
