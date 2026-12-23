"""Run the real agent CLI containers on a private network with a fake API and no host mounts."""
from pathlib import Path
import os
import uuid
import subprocess

root = Path(__file__).resolve().parent
network = 'collivon-test-' + uuid.uuid4().hex
server = network + '-api'
def docker(*args, **options):
    return subprocess.run(['docker', *args], check=True, **options)

docker('network', 'create', '--internal', network)
try:
    source = (root / 'loopback.py').read_text(encoding='utf8').split("if __name__ ==")[0]
    source += "\ntmp='/work'\nThreadingHTTPServer(('0.0.0.0', 8080), Provider).serve_forever()\n"
    process = subprocess.Popen(['docker', 'run', '--rm', '-i', '--network', network, '--name', server,
        '--network-alias', 'mock', '--user=65534:65534', '--read-only', '--cap-drop=ALL',
        'python:3.13-alpine', 'python', '-u', '-'], stdin=subprocess.PIPE)
    try:
        process.stdin.write(source.encode())
        process.stdin.close()
        env = dict(os.environ, COLLIVON_TEST_AGENTS='1', COLLIVON_AGENT_IMAGE='collivon-team-agent:1.1',
                   COLLIVON_AGENT_NETWORK=network, COLLIVON_CODEX_URL='http://mock:8080/v1',
                   COLLIVON_CLAUDE_URL='http://mock:8080')
        subprocess.run([root / 'bin/Release/net10.0-windows/Checks.exe', '--team'], env=env, check=True, timeout=140)
    finally:
        if process.poll() is None:
            docker('rm', '-f', server)
        process.wait(timeout=12)
finally:
    docker('network', 'rm', network)
