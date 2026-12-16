"""Exercise the built CLI with invalid scoped responses on a loopback Ollama stub."""

import http.server
import json
from pathlib import Path
import subprocess
import tempfile
import threading


class Handler(http.server.BaseHTTPRequestHandler):
    """Serve one controlled semantic error per scenario without exposing identities."""

    def log_message(self, *args):
        """Keep the output limited to the phase trace."""

    def request_body(self):
        """Decode the HTTP chunks sent by JsonContent or a fixed-length payload."""
        if "Content-Length" in self.headers:
            return self.rfile.read(int(self.headers["Content-Length"]))
        body = bytearray()
        while length := int(self.rfile.readline().strip(), 16):
            body.extend(self.rfile.read(length))
            self.rfile.readline()
        self.rfile.readline()
        return body

    def do_POST(self):
        """Use actual authorized triplets as the basis for deliberately invalid replies."""
        message = json.loads(self.request_body())["messages"][0]
        prompt = message["content"]
        assert "Élodie" not in prompt and "urn:" not in prompt
        case = self.server.scenario
        result = dict(title="Nikon F3", description="Une fête", keywords=["jeu", "jardin", "fête"])
        if "OBSERVATIONS JSON" in prompt:
            self.server.calls.append("summary")
            photo = json.loads(prompt.split("OBSERVATIONS JSON :")[1])[0]
            face = photo["projection"]["faces"][0]
            other = next(p["id"] for p in photo["projection"]["persons"] if p["id"] != face["person"])
            fact = dict(image=photo["image"], person=face["person"], face=face["id"],
                        observation="Assiettes possibles")
            if case in ("person", "face", "image"):
                fact[case] = "IC_P987"
            if case == "mismatch":
                fact["person"] = other
            result = dict(context="Un jardin", facts=[fact])
        elif message.get("images"):
            self.server.calls.append("initial")
        else:
            self.server.calls.append("revision")
            assert "Assiettes possibles" in prompt
            result["title"] = {
                "foreign": '<ptr type="face" target="#IC_I5IC_F1"/>',
                "bare": "IC_P1",
                "uri": "urn:uuid:abc",
            }.get(case, result["title"])
        reply = json.dumps({"message": {"content": json.dumps(result)}}).encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(reply)))
        self.end_headers()
        self.wfile.write(reply)


def verify(server, folder):
    """Require bounded retries, unchanged sidecars, selective resume and a silent replay."""
    root = Path(__file__).resolve().parents[1]
    fixture = root / "ImageCatalog.Tests/bin/Debug/net10.0/ImageCatalog.Tests.dll"
    cli = root / "ImageCatalog.Cli/bin/Debug/net10.0/ImageCatalog.Cli.dll"
    subprocess.run(["dotnet", fixture, "--reference-fixture", folder], check=True)
    path = folder / "fixture.xmp"
    initial = path.read_bytes()
    for case in ("person", "face", "image", "mismatch", "foreign", "bare", "uri", "ok", "replay"):
        server.scenario = case
        server.calls = []
        result = subprocess.run(["dotnet", cli, "--analyze-references", folder, "--ollama-url",
                                 f"http://127.0.0.1:{server.server_port}"], capture_output=True, timeout=60)
        print(case, result.returncode, server.calls)
        if case == "replay":
            assert not server.calls and result.returncode == 0 and path.read_bytes() == published
        elif case == "ok":
            published = path.read_bytes()
            assert result.returncode == 0 and server.calls == ["revision"] and published != initial
        else:
            expected = ["initial"] if case == "person" else []
            if case == "foreign":
                expected.append("summary")
            phase = "revision" if case in ("foreign", "bare", "uri") else "summary"
            assert result.returncode == 1 and server.calls == expected + [phase] * 3, result.stderr
            assert path.read_bytes() == initial


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Enable Python assertions for this verification.")
    with tempfile.TemporaryDirectory() as work, http.server.HTTPServer(("127.0.0.1", 0), Handler) as stub:
        threading.Thread(target=stub.serve_forever, daemon=True).start()
        try:
            verify(stub, Path(work) / "case")
        finally:
            stub.shutdown()
