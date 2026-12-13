"""Run reignctl's actual enrollment code against an in-memory directory and fake broker."""
import contextlib
import io
import json
from pathlib import Path
import re
import stat
import struct
import sys
from types import SimpleNamespace
import unittest

ROOT = Path(__file__).resolve().parent
SOURCE = (ROOT / 'reignctl').read_text(encoding='utf-8')
CODE = SOURCE.split('    global-keys-status|global-keys-enroll)', 1)[1].split("python3 -I -c '\n", 1)[1].split("\n' \"$command\"", 1)[0]
PRODUCT = json.loads((ROOT.parent / 'distro-product.json').read_text(encoding='utf-8'))
APPROVED = PRODUCT['global_keys']['providers']
LEGACY = ['openrouter', 'nano_gpt', 'atlascloud', 'ollama_cloud', 'custom_openai', 'openai', 'google', 'groq']
CONFIG = '/etc/reignserver/global-keys.json'
SOCKET = '/mnt/wsl/dwemerdistro-keys/keys.sock'


class Fixture:
    def __init__(self):
        self.old = dict(schema='reign-global-keys-v1', client='reign', socket=SOCKET, token='a' * 32)
        self.new = dict(client='reign', socket=SOCKET, token='b' * 32,
                        providers=','.join(APPROVED), refreshExisting=True)
        self.live = list(LEGACY)
        self.pending = list(APPROVED)
        self.requests = []
        self.files = {CONFIG: json.dumps(self.old).encode()}
        self.uid = 0
        self.redirect = False
        self.fault = ''
        self.writes = 0
        self.fd = io.StringIO()

    def info(self, path):
        mode = stat.S_IFDIR | 0o755
        if path == SOCKET:
            mode = stat.S_IFSOCK | 0o666
        if path == CONFIG:
            mode = stat.S_IFLNK if self.redirect else stat.S_IFREG | 0o640
        return SimpleNamespace(st_uid=0, st_mode=mode, st_gid=23, st_nlink=1)

    def connect(self, endpoint):
        assert endpoint == SOCKET
        if self.fault == 'offline':
            raise OSError()

    def send(self, data):
        request = json.loads(data)
        assert request['op'] == 'status' and request['body'] == {}
        fresh = request['token'] == self.new['token']
        self.requests.append('pending' if fresh else 'current')
        ids = self.pending if fresh else self.live
        self.reply = (json.dumps(dict(ok=self.fault != 'unauthorized', outcome='listed',
            keys=[dict(label='private-label')], providers=[dict(provider=x) for x in ids])) + '\n').encode()

    def replace(self, temp, path):
        assert path == CONFIG and temp.startswith(CONFIG + '.')
        self.files[path] = self.fd.getvalue().encode()
        self.writes += 1
        self.live = self.pending

    def flush(self, fd):
        if (self.fault == 'file' and fd == 10) or (self.fault == 'directory' and fd == 11):
            raise OSError()

    def run(self, mode='global-keys-status', targets=None):
        providers = APPROVED if targets is None else targets
        peer = SimpleNamespace(settimeout=lambda _: None, connect=self.connect,
            getsockopt=lambda *_: struct.pack('3i', 123, self.uid, 0), sendall=self.send, recv=lambda _: self.reply)
        sock = SimpleNamespace(AF_UNIX=1, SOCK_STREAM=1, SOL_SOCKET=1, SO_PEERCRED=17,
                               socket=lambda *_: contextlib.nullcontext(peer))
        fake_os = SimpleNamespace(lstat=self.info, path=SimpleNamespace(lexists=lambda p: p in self.files or p == '/etc/reignserver'),
            O_WRONLY=1, O_CREAT=2, O_EXCL=4, O_NOFOLLOW=8, O_RDONLY=16, O_DIRECTORY=32,
            open=lambda p,*_: 11 if p == '/etc/reignserver' else 10,
            fdopen=lambda *_: contextlib.nullcontext(self.fd), fchown=lambda *_: None, fchmod=lambda *_: None,
            fsync=self.flush, close=lambda _: None, replace=self.replace)
        fake_sys = SimpleNamespace(argv=['-c', mode, ','.join(providers)],
            stdin=SimpleNamespace(buffer=io.BytesIO(json.dumps(self.new).encode())), exit=sys.exit)
        modules = dict(os=fake_os, socket=sock, sys=fake_sys, grp=SimpleNamespace(getgrnam=lambda _: SimpleNamespace(gr_gid=23)),
            secrets=SimpleNamespace(token_hex=lambda _: 'fixture'), stat=stat, struct=struct, json=json, re=re,
            time=SimpleNamespace(monotonic=lambda: 1))
        stream = io.StringIO()
        code = 0
        try:
            with contextlib.redirect_stdout(stream):
                exec(CODE, {'__builtins__': {**vars(__import__('builtins')), '__import__': lambda name,*_: modules[name],
                    'open': lambda name,*_: io.BytesIO(self.files[name])}})
        except SystemExit as error:
            code = error.code if isinstance(error.code, int) else 1
        text = stream.getvalue().strip()
        for private in (self.old['token'], self.new['token'], 'private-label'):
            if private in text:
                raise AssertionError('private data in global enrollment output')
        return code, text


class Contracts(unittest.TestCase):
    def test_catalog_requires_all_approved_providers(self):
        ps = (ROOT / 'Connect-GlobalKeys.ps1').read_text(encoding='utf-8')
        check = ps.split("$check = @'\n", 1)[1].split("\n'@", 1)[0]
        for catalog, mode, code in ((APPROVED, 0o644, 0), (LEGACY, 0o644, 1), (APPROVED, 0o666, 1)):
            body = 'const PROVIDERS = [\n' + ''.join("  '" + name + "' => [],\n" for name in catalog) + '];'
            modules = dict(os=SimpleNamespace(stat=lambda _: SimpleNamespace(st_uid=0, st_mode=stat.S_IFREG | mode)),
                sys=SimpleNamespace(argv=['-', ','.join(APPROVED)], exit=sys.exit), re=re, stat=stat)
            with self.assertRaises(SystemExit) as stopped:
                exec(check, {'__builtins__': {**vars(__import__('builtins')), '__import__': lambda name,*_: modules[name],
                    'open': lambda *_,**__: io.StringIO(body)}})
            self.assertEqual(stopped.exception.code, code)

    def test_legacy_upgrade_and_second_run(self):
        fx = Fixture()
        self.assertEqual(len(LEGACY), 8)
        self.assertTrue(set(LEGACY) | {'ploofy'} <= set(APPROVED))
        self.assertEqual(fx.run(), (0, 'stale'))
        self.assertEqual(fx.run('global-keys-enroll'), (0, 'stored'))
        self.assertEqual(fx.run(), (0, 'current'))
        self.assertEqual(fx.run('global-keys-enroll'), (3, 'reign-keys-not-written'))
        self.assertEqual(fx.writes, 1)
        self.assertEqual(json.loads(fx.files[CONFIG])['providers'], sorted(APPROVED))
        self.assertEqual(fx.run(targets=APPROVED + ['future_slot']), (0, 'stale'))

    def test_custom_grants_and_recheck_before_store(self):
        for ids in (LEGACY[:-1], LEGACY + ['unrelated'], list(reversed(APPROVED))):
            fx = Fixture()
            self.assertEqual(fx.run(), (0, 'stale'))
            fx.live = ids
            self.assertEqual(fx.run()[1], 'current' if set(ids) == set(APPROVED) else 'custom')
            self.assertEqual(fx.run('global-keys-enroll'), (3, 'reign-keys-not-written'))
            self.assertEqual(fx.writes, 0)

    def test_missing_and_explicit_setup(self):
        fx = Fixture()
        fx.files.clear()
        self.assertEqual(fx.run(), (0, 'absent'))
        self.assertEqual(fx.run('global-keys-enroll')[0], 3)
        del fx.new['refreshExisting']
        self.assertEqual(fx.run('global-keys-enroll'), (0, 'stored'))
        self.assertFalse(fx.requests)

    def test_peer_and_file_checks_before_disclosure(self):
        for attribute, value in [('uid', 1000), ('redirect', True), ('fault', 'offline')]:
            fx = Fixture()
            setattr(fx, attribute, value)
            self.assertEqual(fx.run()[0], 1)
            self.assertEqual(fx.run('global-keys-enroll')[0], 3)
            self.assertFalse(fx.requests)
            self.assertEqual(fx.writes, 0)

    def test_invalid_stage_or_pre_write_failure(self):
        for fault in ('denied', 'extra', 'file', 'unauthorized'):
            fx = Fixture()
            original = fx.files[CONFIG]
            fx.fault = fault
            if fault == 'denied':
                fx.pending = LEGACY
            if fault == 'extra':
                fx.pending = APPROVED + ['unrelated']
            self.assertEqual(fx.run('global-keys-enroll'), (3, 'reign-keys-not-written'))
            self.assertEqual(fx.files[CONFIG], original)
            self.assertEqual(fx.writes, 0)

    def test_uncertain_after_replace_must_not_discard(self):
        fx = Fixture()
        fx.fault = 'directory'
        self.assertEqual(fx.run('global-keys-enroll'), (1, ''))
        self.assertEqual(fx.writes, 1)
        self.assertEqual(fx.run(), (0, 'current'))


if __name__ == '__main__':
    result = unittest.main(exit=False).result
    if not result.wasSuccessful():
        sys.exit(1)
    print(json.dumps(dict(schema='reign-global-grants-python-v1', passed=result.testsRun, nativeCalls=0)))
