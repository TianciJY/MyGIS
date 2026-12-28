"""Download the public, pinned official 8B release; never upload user data."""
import hashlib
import json
from pathlib import Path
import urllib.request

REPO = 'ronniejiangC/RS-OPSD'
REVISION = '819311b8b0f3d9299cf63b7b465028f0f0313b1d'
ROOT = Path(__file__).resolve().parents[2] / 'optional' / 'rs-opsd' / 'model'

if __name__ == '__main__':
    from huggingface_hub import snapshot_download
    ROOT.mkdir(parents=True, exist_ok=True)
    snapshot_download(REPO, revision=REVISION, local_dir=str(ROOT), token=False,
                      allow_patterns=['*.json', '*.jinja', '*.safetensors'], max_workers=2)
    with urllib.request.urlopen(f'https://huggingface.co/api/models/{REPO}/revision/{REVISION}?blobs=true', timeout=60) as response:
        metadata = json.load(response)
    verified = []
    for entry in metadata['siblings']:
        path = ROOT / entry['rfilename']
        if not path.exists(): continue
        if path.stat().st_size != entry['size']: raise RuntimeError(f'Incomplete download: {path.name}')
        digest = hashlib.sha256()
        with path.open('rb') as stream:
            for block in iter(lambda: stream.read(8 * 1024**2), b''): digest.update(block)
        expected = entry.get('lfs', {}).get('sha256')
        if expected and expected != digest.hexdigest(): raise RuntimeError(f'Checksum mismatch: {path.name}')
        verified.append(dict(file=path.name, bytes=path.stat().st_size, sha256=digest.hexdigest()))
        print('Verified', path.name, flush=True)
    (ROOT.parent / 'model-manifest.json').write_text(json.dumps(dict(repo=REPO, revision=REVISION, files=verified), indent=2), encoding='utf-8')
    print('Official 8B model downloaded and verified', flush=True)
