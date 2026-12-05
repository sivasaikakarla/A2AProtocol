"""Loopback-only deterministic NIM fixture for the workspace CI job."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json


class Provider(BaseHTTPRequestHandler):
    def do_POST(self):
        data = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if self.path == "/v1/embeddings":
            if "simulate embedding failure" in data["input"]:
                self.send_error(503)
                return
            result = {"data": [{"index": i, "embedding": [1] + [0] * 1023} for i in range(len(data["input"]))]}
        elif self.path == "/v1/chat/completions":
            system, user = [m["content"] for m in data["messages"]]
            if "retrieval researcher" in system:
                answer = "pager escalation minutes"
            elif "evidence reviewer" in system:
                packet = json.loads(user)
                claims = [{"source": 1, "claim": "Unsupported", "quote": "This quote does not exist."}]
                if packet["question"] != "unsupported evidence":
                    source = next(s for s in packet["sources"] if "twelve minutes" in s["text"])
                    claims.append({"source": source["source"], "claim": "Escalate after twelve minutes.", "quote": source["text"]})
                answer = json.dumps(claims)
            else:
                self.send_error(400)
                return
            result = {"choices": [{"message": {"content": answer}}]}
        else:
            self.send_error(404)
            return
        body = json.dumps(result).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


if __name__ == "__main__":
    ThreadingHTTPServer(("127.0.0.1", 5191), Provider).serve_forever()
