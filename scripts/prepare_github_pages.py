"""Prepare jasna-ltx-site for static GitHub Pages hosting.

Downloads every /api/img image whose width is 120/360/800 (avatars + covers)
from its original host, converts it to WebP under covers/, and rewrites the
data file to relative static paths. w=900 long shots are only used in the
lightbox and are rewritten to their direct original URLs instead.
"""
import hashlib
import io
import json
import os
import re
import time
import urllib.parse
from concurrent.futures import ThreadPoolExecutor, as_completed

import requests
from PIL import Image

ROOT = r'E:\个人源码\jasna-ltx-site'
DATA = os.path.join(ROOT, 'data', 'movies.json')
OUT = os.path.join(ROOT, 'covers')
os.makedirs(OUT, exist_ok=True)

data = json.load(open(DATA, encoding='utf-8'))
tasks = {}


def key_for(orig, w, h):
    return hashlib.md5((orig + '|' + str(w) + '|' + str(h)).encode()).hexdigest()[:12]


def collect(node):
    if isinstance(node, str):
        if '/api/img' not in node:
            return
        m = re.search(r'[?&]u=([^&]+)', node)
        if not m:
            return
        orig = urllib.parse.unquote(m.group(1))
        wm = re.search(r'[?&]w=(\d+)', node)
        hm = re.search(r'[?&]h=(\d+)', node)
        w = int(wm.group(1)) if wm else 360
        h = int(hm.group(1)) if hm else None
        if w == 900:
            return
        tasks[key_for(orig, w, h)] = (orig, w, h)
    elif isinstance(node, dict):
        for v in node.values():
            collect(v)
    elif isinstance(node, list):
        for v in node:
            collect(v)


collect(data)
print('download tasks:', len(tasks), flush=True)

headers = {'Referer': 'https://javdb.com/',
           'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36'}


def fetch_one(item):
    key, (orig, w, h) = item
    path = os.path.join(OUT, key + '.webp')
    if os.path.exists(path) and os.path.getsize(path) > 100:
        return key, True, 'cached'
    err = 'unknown'
    for attempt in range(3):
        try:
            r = requests.get(orig, headers=headers, timeout=25)
            if r.status_code != 200:
                raise Exception('http %s' % r.status_code)
            im = Image.open(io.BytesIO(r.content)).convert('RGB')
            if im.width > w:
                nh = max(1, round(im.height * w / im.width))
                im = im.resize((w, nh), Image.LANCZOS)
            if h and im.height > h and abs(im.width / im.height - w / h) < 0.15:
                nh = h
                nw = max(1, round(im.width * h / im.height))
                im = im.resize((nw, nh), Image.LANCZOS)
            im.save(path, 'WEBP', quality=80, method=2)
            return key, True, 'ok'
        except Exception as e:
            err = str(e)[:120]
            time.sleep(1 + attempt)
    return key, False, err


results = {}
with ThreadPoolExecutor(max_workers=16) as ex:
    futures = {ex.submit(fetch_one, it): it[0] for it in tasks.items()}
    for i, f in enumerate(as_completed(futures), 1):
        k, ok, msg = f.result()
        results[k] = ok
        if i % 250 == 0:
            print('downloaded %d/%d' % (i, len(tasks)), flush=True)

failed = [k for k, ok in results.items() if not ok]
print('ok:', len(results) - len(failed), 'failed:', len(failed), flush=True)
if failed:
    print('failed examples:', [(tasks[k][0][:90], k) for k in failed[:5]], flush=True)

replaced = 0


def repl(node):
    global replaced
    if isinstance(node, str):
        if '/api/img' not in node:
            return node
        m = re.search(r'[?&]u=([^&]+)', node)
        if not m:
            return node
        orig = urllib.parse.unquote(m.group(1))
        wm = re.search(r'[?&]w=(\d+)', node)
        hm = re.search(r'[?&]h=(\d+)', node)
        w = int(wm.group(1)) if wm else 360
        h = int(hm.group(1)) if hm else None
        replaced += 1
        if w == 900:
            return orig
        key = key_for(orig, w, h)
        if results.get(key):
            return 'covers/' + key + '.webp'
        return orig
    if isinstance(node, dict):
        return {k: repl(v) for k, v in node.items()}
    if isinstance(node, list):
        return [repl(v) for v in node]
    return node


data = repl(data)
with open(DATA, 'w', encoding='utf-8') as f:
    json.dump(data, f, ensure_ascii=False, separators=(',', ':'))
print('rewritten URLs:', replaced, flush=True)
