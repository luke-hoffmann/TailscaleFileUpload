"""Renders upright synthetic pages (print and handwriting fonts) and cuts them into training squares with prep.py.

    python gen.py data-train.npz 4000 1000      # 4000 pages, seeds from 1000
    python gen.py data-val.npz 400 900000
    python gen.py preview/p 4 100 preview      # just write 4 pages as JPEGs to look at

Handwriting fonts come from fonts/ (fetch_fonts.sh), print fonts from the system font folder."""
import sys, glob, random
import numpy as np, cv2
from PIL import Image, ImageDraw, ImageFont
from multiprocessing import Pool
import os; sys.path.insert(0, os.path.dirname(os.path.abspath(__file__))); import prep

HAND = sorted(glob.glob(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'fonts', '*.ttf')))
PRINT = sorted(f for f in glob.glob('/usr/share/fonts/truetype/**/*.tt[fc]', recursive=True)
               if not any(k in f.lower() for k in ('japanese', 'wqy', 'ipa', 'symbol', 'emoji', 'noto', 'opensymbol')))
WORDS = ("the of and to in is for that with on as by this be are from at or an it not have was will your our we they "
         "invoice total amount payment date due account balance customer statement number please return section page "
         "probability expected value distribution rate minutes average arrival service quantity price tax order note "
         "Monday January Street Suite Phone Email Reference Policy Agreement shall because therefore solve answer find "
         "mean variance exponential memoryless hours checked calc given let assume then so if thus hence proof lemma "
         "homework problem chapter question part exam quiz lab report data result figure table graph").split()

def frag(r):
    k = r.random()
    if k < 0.35: return ' '.join(r.choice(WORDS) for _ in range(r.randint(1, 6)))
    if k < 0.5: return f"{r.choice('abcdefghij')}) " + ' '.join(r.choice(WORDS) for _ in range(r.randint(1, 4)))
    if k < 0.65: return f"P(X{r.choice(['<', '>', '=', '<=', '>='])}{r.randint(0, 9)}) = {r.randint(1, 99)}.{r.randint(0, 9999)}%"
    if k < 0.75: return f"{r.choice('xyzTtλμσ')} = {r.randint(1, 30)}{r.choice(['', '.5', '/2', 'min'])}"
    if k < 0.85: return f"{r.randint(1, 9)}e{r.choice(['', '+', '-'])}{r.randint(1, 9)}x + {r.randint(1, 99)} = {r.randint(1, 999)}"
    if k < 0.93: return f"${r.randint(1, 9999)}.{r.randint(10, 99)}  {r.choice(WORDS)}"
    return ' '.join(r.choice(WORDS).capitalize() for _ in range(r.randint(1, 4)))

def render_page(seed):
    r = random.Random(seed)
    hand = r.random() < 0.65
    W, H = r.choice([(1100, 1420), (1420, 1100), (1100, 1560), (700, 1500), (1300, 1000)])
    paper = r.randint(200, 255)
    img = Image.new('L', (W, H), paper); d = ImageDraw.Draw(img)
    font_path = r.choice(HAND if hand else PRINT)
    base = r.choice([20, 26, 32, 40, 50]) if hand else r.choice([16, 20, 24, 30, 38])
    ink_level = r.randint(0, 90)
    lh = int(base * r.uniform(1.3, 2.2))
    margin = int(W * r.uniform(0.03, 0.12))
    if hand and r.random() < 0.4:  # ruled notebook paper
        for y in range(int(H * 0.08), H, lh): d.line([(0, y), (W, y)], fill=paper - r.randint(20, 60), width=1)
    y = int(H * r.uniform(0.02, 0.1)); ystop = H * r.uniform(0.55, 0.97)
    fonts = {}
    def font(sz):
        sz = max(8, int(sz))
        if sz not in fonts: fonts[sz] = ImageFont.truetype(font_path, sz)
        return fonts[sz]
    while y < ystop:
        x = margin + (r.randint(0, 3) * base * 2 if r.random() < 0.3 else r.randint(0, base // 2))
        line_y = y
        for _ in range(r.randint(1, 4)):
            t = frag(r)
            for word in t.split(' '):
                sz = base * (r.uniform(0.85, 1.15) if hand else 1)
                f = font(sz)
                wy = line_y + (r.uniform(-0.12, 0.12) * base if hand else 0)
                wl = d.textlength(word, font=f)
                if x + wl > W - margin: break
                if hand and r.random() < 0.85:  # each word on its own tile: small rotation
                    tile = Image.new('L', (int(wl + base * 2), int(base * 3)), 0)
                    ImageDraw.Draw(tile).text((base, base * 0.6), word, fill=255, font=f)
                    tile = tile.rotate(r.uniform(-5, 5), resample=Image.BILINEAR, center=(base, base * 1.6))
                    img.paste(Image.new('L', tile.size, ink_level), (int(x - base), int(wy - base * 0.6)), tile)
                else:
                    d.text((x, wy), word, fill=ink_level, font=f)
                if r.random() < 0.12:  # superscript
                    sup = r.choice(['2', '-3', '-λt', 'n', '-1', '3'])
                    sf = font(sz * 0.6); d.text((x + wl + 2, wy - sz * 0.35), sup, fill=ink_level, font=sf)
                    wl += d.textlength(sup, font=sf) + 2
                x += wl + d.textlength(' ', font=f) * r.uniform(0.8, 1.6)
            if r.random() < 0.1:  # boxed answer
                bx0 = x; t2 = f"{r.randint(1, 99)}.{r.randint(10, 9999)}%"; f = font(base)
                d.text((x + 8, line_y), t2, fill=ink_level, font=f); tl = d.textlength(t2, font=f)
                d.rectangle([bx0, line_y - base * 0.2, bx0 + tl + 16, line_y + base * 1.3], outline=ink_level, width=max(1, base // 14))
                x += tl + 30
        if r.random() < 0.12:  # fraction below: numerator / bar / denominator
            f = font(base * 0.9); fx = margin + r.randint(0, W // 3)
            num = f"{r.randint(1, 9)}e{r.choice(['', '^-3', '^-2'])}"; den = f"{r.randint(1, 9)}!"
            d.text((fx, y + lh), num, fill=ink_level, font=f)
            d.line([(fx - 4, y + lh + base * 1.15), (fx + base * 2.5, y + lh + base * 1.1)], fill=ink_level, width=max(1, base // 14))
            d.text((fx + base * 0.5, y + lh + base * 1.2), den, fill=ink_level, font=f)
            y += lh
        y += lh * (r.uniform(1, 1.6) if r.random() < 0.3 else 1)
    a = np.array(img, dtype=np.uint8)
    if hand and r.random() < 0.5:   # slant
        sh = r.uniform(-0.25, 0.25)
        a = cv2.warpAffine(a, np.float32([[1, sh, -sh * H / 2], [0, 1, 0]]), (W, H), borderValue=paper)
    if r.random() < 0.5:   # stroke weight
        k = np.ones((2, 2), np.uint8)
        a = cv2.erode(a, k) if r.random() < 0.6 else cv2.dilate(a, k)
    if r.random() < 0.35:  # show-through from the back of the sheet: faint mirrored copy
        a = np.minimum(a, (255 - (255 - cv2.flip(a, 1).astype(np.float32)) * r.uniform(0.1, 0.25))).astype(np.uint8)
    ang = r.uniform(-4, 4)
    a = cv2.warpAffine(a, cv2.getRotationMatrix2D((W / 2, H / 2), ang, 1), (W, H), borderValue=paper)
    gy, gx = np.mgrid[0:H, 0:W].astype(np.float32)   # uneven light
    light = 1 - r.uniform(0, 0.35) * ((gx / W) * r.uniform(-1, 1) + (gy / H) * r.uniform(-1, 1)) ** 2
    a = np.clip(a * light + np.random.default_rng(seed).normal(0, r.uniform(1, 7), a.shape), 0, 255).astype(np.uint8)
    if r.random() < 0.5: a = cv2.GaussianBlur(a, (0, 0), r.uniform(0.4, 1.4))
    if r.random() < 0.3: a = cv2.resize(cv2.resize(a, None, fx=0.5, fy=0.5, interpolation=cv2.INTER_AREA), (W, H))
    _, enc = cv2.imencode('.jpg', a, [cv2.IMWRITE_JPEG_QUALITY, r.randint(40, 95)])
    return cv2.imdecode(enc, cv2.IMREAD_GRAYSCALE), hand

def work(seed):
    a, hand = render_page(seed)
    p, _ = prep.patches(a)
    if p is None: return None
    return (p * 255).astype(np.uint8), hand

if __name__ == '__main__':
    out, n, s0 = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
    if len(sys.argv) > 4:   # preview pages
        for i in range(n): cv2.imwrite(f'{out}-{i}.jpg', render_page(s0 + i)[0])
        sys.exit()
    with Pool(4) as pool: res = [x for x in pool.map(work, range(s0, s0 + n), chunksize=8) if x is not None]
    X = np.concatenate([x for x, _ in res]); page = np.concatenate([np.full(len(x), i) for i, (x, _) in enumerate(res)])
    hand = np.concatenate([np.full(len(x), h) for x, h in res])
    np.savez_compressed(out, X=X, page=page, hand=hand)
    print(X.shape, hand.mean())
