"""Run both installed CLIs against synthetic responses on loopback only, after a Release build."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Thread
import json
import os
import subprocess
import sys

class Provider(BaseHTTPRequestHandler):
    received = set()
    def log_message(self, *args):
        pass

    def do_POST(self):
        body = self.rfile.read(int(self.headers.get('Content-Length', 0)))
        reply = 'local-ok'
        if b'parallel-practice' in body:
            assert b'private-test-chat' not in body
            if b'parallel-plan' in body and b'parallel-risk' in body:
                reply = 'parallel-report'
            elif '/messages' in self.path:
                reply = 'parallel-risk'
            else:
                reply = 'parallel-plan'
            Provider.received.add(reply)
        elif b'pair-practice' in body:
            if '/messages' in self.path:
                assert b'corrected-by-agent' in body and b'history-visible' in body
                Provider.received.add('review')
                reply = 'approved-in-review'
            else:
                assert b'history-visible' in body
                Provider.received.add('edit')
                reply = json.dumps(dict(summary='changed', files=[dict(name='review.txt',
                    text='corrected-by-agent\n')]))
        elif b'delivery.sh' in body:
            assert b'private-test-chat' not in body and b'check 29999' in body
            Provider.received.add('practice')
        if b'attachment-test' in body and (b'input_image' in body or b'image/png' in body):
            Provider.received.add('claude' if '/messages' in self.path else 'codex')
        self.send_response(200)
        self.send_header('Content-Type', 'text/event-stream')
        self.end_headers()

        def event(kind, **values):
            data = json.dumps(dict(type=kind, **values))
            self.wfile.write(f'event: {kind}\ndata: {data}\n\n'.encode())

        if '/messages' in self.path:
            event('message_start', message=dict(id='msg_1', type='message', role='assistant',
                  model='claude-sonnet-4-5', content=[], usage=dict(input_tokens=11, output_tokens=0)))
            approval = b'test-approval' in body and b'toolu_demo' not in body
            if approval:
                event('content_block_start', index=0, content_block=dict(type='tool_use', id='toolu_demo', name='Write', input={}))
                args = dict(file_path=str(Path(tmp, 'denied.txt')), content='check')
                event('content_block_delta', index=0, delta=dict(type='input_json_delta', partial_json=json.dumps(args)))
            else:
                event('content_block_start', index=0, content_block=dict(type='text', text=''))
                event('content_block_delta', index=0, delta=dict(type='text_delta', text=reply))
            event('content_block_stop', index=0)
            event('message_delta', delta=dict(stop_reason='tool_use' if approval else 'end_turn', stop_sequence=None), usage=dict(output_tokens=2))
            event('message_stop')
        else:
            item = dict(id='msg_1', type='message', role='assistant', content=[])
            event('response.created', response=dict(id='resp_1', status='in_progress', output=[]))
            event('response.output_item.added', item=item, output_index=0)
            event('response.output_text.delta', item_id='msg_1', output_index=0, content_index=0, delta=reply)
            item['content'] = [dict(type='output_text', text=reply, annotations=[])]
            event('response.output_item.done', item=item, output_index=0)
            event('response.completed', response=dict(id='resp_1', status='completed', output=[item],
                  usage=dict(input_tokens=11, output_tokens=2, total_tokens=13)))

if __name__ == '__main__':
    exe = Path(__file__).resolve().parent / 'bin/Release/net10.0-windows/Checks.exe'
    with ThreadingHTTPServer(('127.0.0.1', 0), Provider) as server, TemporaryDirectory() as tmp:
        Thread(target=server.serve_forever, daemon=True).start()
        base = 'http://127.0.0.1:' + str(server.server_port)
        Path(tmp, 'config.toml').write_text(f'''model_provider="mock"
model="gpt-5"
[model_providers.mock]
name="Loopback"
base_url="{base}/v1"
wire_api="responses"
''')
        env = {k:v for k,v in os.environ.items() if k.upper() in {
            'PATH','SYSTEMROOT','WINDIR','COMSPEC','TEMP','TMP','PATHEXT','PROGRAMFILES','PROGRAMFILES(X86)','OS','PROCESSOR_ARCHITECTURE'}}
        env.update(CODEX_HOME=tmp, CLAUDE_CONFIG_DIR=tmp, ANTHROPIC_API_KEY='local-test',
                   ANTHROPIC_BASE_URL=base, OPENAI_BASE_URL=base+'/v1', HOME=tmp, USERPROFILE=tmp,
                   CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC='1', NO_PROXY='127.0.0.1',
                   HTTP_PROXY='http://127.0.0.1:1', HTTPS_PROXY='http://127.0.0.1:1')
        try:
            if '--team-practice' in sys.argv:
                env['CODEX_API_KEY'] = 'local-test'
                options = ['--docker'] if '--docker' in sys.argv else []
                subprocess.run([exe, '--team-practice', *options], env=env, cwd=tmp, check=True, timeout=180)
                assert Provider.received == {'practice', 'edit', 'review','parallel-plan','parallel-risk','parallel-report'}, Provider.received
                print('PASS: only the selected file and question reached the loopback model')
                sys.exit()
            subprocess.run([exe, '--local-cli'], env=env, cwd=tmp, check=True, timeout=90)
            assert Provider.received == {'codex', 'claude'}, Provider.received
            print('PASS: both local endpoints received attachment text and image')
        finally:
            server.shutdown()
