#!/usr/bin/env python3
# Testing helper (experimental mod support, mods/README.md): install Risk of Rain 2 mods from Thunderstore,
# with their dependencies, into a BepInEx folder in r2modman's layout (plugins/<Author-Name>/...).
#   mods/tools/tsinstall.py <BepInEx dir> <Author-Name> [...]
# Downloads go to .work/mods (the package index, about 50 MB, and the mods' zips).
import json, os, subprocess, sys, shutil, zipfile
WORK = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '.work', 'mods')
os.makedirs(os.path.join(WORK, 'dl'), exist_ok=True)
INDEX = os.path.join(WORK, 'ror2-packages.json')
if not os.path.exists(INDEX):
    subprocess.run(['curl', '-sSLf', '--compressed', '-o', INDEX, 'https://thunderstore.io/c/riskofrain2/api/v1/package/'], check=True)
idx = {p['full_name']: p for p in json.load(open(INDEX))}
bep = sys.argv[1]; done = set()

def install(name):
    if name in done: return
    done.add(name)
    p = idx[name]; v = p['versions'][0]
    for dep in v['dependencies']:
        install(dep.rsplit('-', 1)[0])
    z = os.path.join(WORK, 'dl', v['full_name'] + '.zip')
    if not os.path.exists(z):
        subprocess.run(['curl', '-sSLf', '-o', z, v['download_url']], check=True)
    with zipfile.ZipFile(z) as zf:
        for m in zf.infolist():
            if m.is_dir(): continue
            parts = m.filename.replace('\\', '/').split('/')
            if name == 'bbepis-BepInExPack':
                # RoR2's BepInExPack: the contents of BepInExPack/ go into the game folder (BepInEx/core, ...)
                if parts[0] != 'BepInExPack' or len(parts) < 2: continue
                dest = os.path.join(os.path.dirname(os.path.abspath(bep)), *parts[1:])
                os.makedirs(os.path.dirname(dest), exist_ok=True)
                with zf.open(m) as src, open(dest, 'wb') as out: shutil.copyfileobj(src, out)
                continue
            if parts[0].lower() == 'bepinex': parts = parts[1:]
            top = parts[0].lower() if len(parts) > 1 else ''
            if top in ('plugins', 'patchers', 'monomod', 'core'):
                dest = os.path.join(bep, top, name, *parts[1:])
            elif top == 'config':
                dest = os.path.join(bep, 'config', *parts[1:])
            elif len(parts) == 1 and parts[0].lower() in ('manifest.json', 'readme.md', 'icon.png', 'changelog.md', 'license', 'license.md', 'license.txt'):
                dest = os.path.join(bep, 'plugins', name, parts[0])
            else:
                dest = os.path.join(bep, 'plugins', name, *parts)
            os.makedirs(os.path.dirname(dest), exist_ok=True)
            with zf.open(m) as src, open(dest, 'wb') as out: shutil.copyfileobj(src, out)
    print('installed %s %s (%dK)' % (name, v['version_number'], v['file_size'] // 1024))

for n in sys.argv[2:]: install(n)
