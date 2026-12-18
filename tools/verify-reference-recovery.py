"""Exercise the built CLI with invalid scoped responses on a loopback Ollama stub."""

import base64
import struct
import hashlib
import http.server
import xml.etree.ElementTree as ET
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
        request = json.loads(self.request_body())
        assert request["stream"] is True and request["think"] is False
        message = request["messages"][0]
        prompt = message["content"]
        assert "urn:" not in prompt
        if self.server.scenario == "named" and "OBSERVATIONS JSON" not in prompt:
            if message.get("images"):
                preview = base64.b64decode(message["images"][0], validate=True)
                assert struct.unpack(">II", preview[16:24]) == (512, 256)
                start = prompt.index('{"schemaVersion":2,')
                projection, _ = json.JSONDecoder().raw_decode(prompt[start:])
                assert projection["image"] == dict(width=512, height=256, coordinates="normalized-top-left")
                face = projection["faces"][0]
                assert face["id"] == "IC_F1" and face["person"] in {p["id"] for p in projection["persons"]}
                assert face["region"] == dict(x=.01, y=.1, w=.2, h=.4)
            assert prompt.count('"name":"Élodie"') == 2 and prompt.count('"aliasRequired":true') == 2
        else:
            assert "Élodie" not in prompt
        assert "crochets" in prompt and "<ptr" not in prompt
        case = self.server.scenario
        result = dict(title="Nikon F3", description="Une fête", keywords=["jeu", "jardin", "fête"])
        if case == "reserved":
            if "OBSERVATIONS JSON" in prompt:
                self.server.calls.append("summary")
                photo = json.loads(prompt.split("OBSERVATIONS JSON :")[1])[0]
                assert photo["image"] == "IC_I2"
                assert [person["id"] for person in photo["projection"]["persons"]] == ["IC_P2", "IC_P3", "IC_P4"]
                assert "Marty" not in prompt and "[IC_P4]" in json.dumps(photo["observation"])
                result = dict(context="Un lac", facts=[])
            else:
                self.server.calls.append("initial" if message.get("images") else "revision")
                assert '"name":"Pierre Marty"' in prompt
                result["title"] = "Pierre Marty contemple le lac"
        elif "OBSERVATIONS JSON" in prompt:
            self.server.calls.append("summary")
            photo = json.loads(prompt.split("OBSERVATIONS JSON :")[1])[0]
            face = photo["projection"]["faces"][0]
            assert "[" + face["id"] + "]" in json.dumps(photo["observation"])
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
            result["title"] = "Portrait de [IC_F1]"
        else:
            self.server.calls.append("revision")
            assert "Assiettes possibles" in prompt
            assert "[IC_I1IC_F1]" in prompt
            result["title"] = {
                "foreign": '[IC_I5IC_F1]',
                "bare": "IC_P1",
                "uri": "urn:uuid:abc",
            }.get(case, "[IC_I1IC_F1]")
        reply = json.dumps({"done": True, "message": {"content": json.dumps(result)}}).encode()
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
    image = folder / "fixture.jpg"
    digest = hashlib.sha256(image.read_bytes()).digest()
    initial = path.read_bytes()
    for case in ("person", "face", "image", "mismatch", "foreign", "bare", "uri", "ok", "replay"):
        server.scenario = case
        server.calls = []
        result = subprocess.run(["dotnet", cli, "--analyze-references", folder, "--aliases-only", "--ollama-url",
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


    # Seed external terms including a decomposed equivalent of the model's "fête".
    tree = ET.parse(path)
    bag = tree.find(".//{http://purl.org/dc/elements/1.1/}subject/{*}Bag")
    bag.clear()
    for term in ("Vacances", " FE\u0302TE ", "jeu"):
        ET.SubElement(bag, "{http://www.w3.org/1999/02/22-rdf-syntax-ns#}li").text = term
    tree.write(path, encoding="utf-8")
    replaced = False
    for mode in ("preserve", "merge", "complete", "merge", "replace", "merge"):
        print("Keyword policy", mode, flush=True)
        subprocess.run(["dotnet", cli, "--analyze-references", folder, "--aliases-only", "--ollama-url",
                        f"http://127.0.0.1:{server.server_port}", "--keywords-mode", mode],
                       check=True, stdout=subprocess.PIPE, timeout=60)
        values = [item.text for item in ET.parse(path).findall(
            ".//{http://purl.org/dc/elements/1.1/}subject/{*}Bag/{*}li")]
        replaced |= mode == "replace"
        if replaced:
            assert values == ["jeu", "jardin", "fête"], values
        else:
            assert values[:3] == ["Vacances", " FE\u0302TE ", "jeu"], values
            assert not values[3:], values  # Manual removal of the earlier AI term survives until Replace.
    # Changing the disclosure profile invalidates inference once, even with identical sources.
    server.scenario = "named"
    for expected in (["initial", "summary", "revision"], []):
        server.calls = []
        subprocess.run(["dotnet", cli, "--directory", folder, "--ollama-url",
                        f"http://127.0.0.1:{server.server_port}"],
                       check=True, stdout=subprocess.PIPE, timeout=60)
        print("Named profile", server.calls)
        assert server.calls == expected
    assert hashlib.sha256(image.read_bytes()).digest() == digest
    print("Keyword transitions and original integrity passed.")


def verify_reserved(server, folder):
    """Check collective aliases, plain-name conversion and offline rename on external IPTC."""
    cli = Path(__file__).resolve().parents[1] / "ImageCatalog.Cli/bin/Debug/net10.0/ImageCatalog.Cli.dll"
    path = folder / "fixture.xmp"
    items = "".join(f"""
        <rdf:li rdf:parseType="Resource">
          <p:PersonName><rdf:Alt><rdf:li xml:lang="x-default">{name}</rdf:li></rdf:Alt></p:PersonName>
          <p:PersonId><rdf:Bag><rdf:li>https://example.org/{i}</rdf:li></rdf:Bag></p:PersonId>
        </rdf:li>""" for i, name in enumerate(["IC_P1", "IC_I1", "Pierre Marty"]))
    path.write_text(f"""<rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"
        xmlns:p="http://iptc.org/std/Iptc4xmpExt/2008-02-29/">
        <rdf:Description rdf:about=""><p:PersonInImageWDetails><rdf:Bag>{items}</rdf:Bag>
        </p:PersonInImageWDetails></rdf:Description></rdf:RDF>""", encoding="utf-8")
    server.scenario = "reserved"
    server.calls = []
    subprocess.run(["dotnet", cli, "--directory", folder, "--ollama-url",
                    f"http://127.0.0.1:{server.server_port}"], check=True, stdout=subprocess.PIPE, timeout=60)
    tree = ET.parse(path)
    label = tree.findall(".//{*}PersonName/{*}Alt/{*}li")[-1]
    assert label.text == "Pierre Marty"
    label.text = "Paul"
    tree.write(path, encoding="utf-8")
    subprocess.run(["dotnet", cli, "--resolve-people-references", folder],
                   check=True, stdout=subprocess.PIPE, timeout=60)
    assert ET.parse(path).find(".//{*}title/{*}Alt/{*}li").text == "Paul contemple le lac"
    assert server.calls == ["initial", "summary", "revision"]
    print("Reserved aliases and offline rename passed.")


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Enable Python assertions for this verification.")
    with tempfile.TemporaryDirectory() as work, http.server.HTTPServer(("127.0.0.1", 0), Handler) as stub:
        threading.Thread(target=stub.serve_forever, daemon=True).start()
        try:
            verify(stub, Path(work) / "case")
            verify_reserved(stub, Path(work) / "case")
        finally:
            stub.shutdown()
