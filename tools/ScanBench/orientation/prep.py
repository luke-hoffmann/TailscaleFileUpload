"""Page -> squares of ink for the orientation model. Taildrop.Core/Scanning/PageOrientation.cs mirrors this exactly."""
import numpy as np, cv2
P = 64            # patch size
TARGET = 12.0     # typical character size after scaling, px
MAX_PATCHES = 64

def ink(gray):
    """0..1 darkness relative to the local paper; faint marks (show-through, shadows) are dropped."""
    h, w = gray.shape
    s = 1600.0 / max(h, w)
    if s < 1: gray = cv2.resize(gray, (max(1, round(w * s)), max(1, round(h * s))), interpolation=cv2.INTER_AREA)
    k = max(15, max(gray.shape) // 40) | 1
    bg = cv2.morphologyEx(gray, cv2.MORPH_CLOSE, cv2.getStructuringElement(cv2.MORPH_RECT, (k, k)))
    bg = cv2.blur(bg, (k, k)).astype(np.float32)
    d = (bg - gray.astype(np.float32)) / np.maximum(bg, 1)
    return np.clip((d - 0.12) / 0.4, 0, 1)

def char_size(v):
    b = (v > 0.5).astype(np.uint8)
    n, _, st, _ = cv2.connectedComponentsWithStats(b, connectivity=8)
    if n <= 1: return None
    big = np.maximum(st[1:, 2], st[1:, 3]); area = st[1:, 4]
    lim = max(v.shape) / 8
    keep = big[(area >= 8) & (big >= 4) & (big <= lim)]
    if len(keep) < 5: return None
    return float(np.median(keep))

def patches(gray):
    """Returns (patches float32 [n,P,P], scale) or (None, None) when there is too little text."""
    v = ink(gray)
    s = char_size(v)
    if s is None: return None, None
    f = min(2.0, max(0.2, TARGET / s))
    h, w = v.shape
    v = cv2.resize(v, (max(P, round(w * f)), max(P, round(h * f))), interpolation=cv2.INTER_AREA if f < 1 else cv2.INTER_LINEAR)
    h, w = v.shape
    step = P // 2
    integ = cv2.integral(v)
    cand = []
    for y in range(0, h - P + 1, step):
        for x in range(0, w - P + 1, step):
            m = (integ[y + P, x + P] - integ[y, x + P] - integ[y + P, x] + integ[y, x]) / (P * P)
            if 0.03 <= m <= 0.25: cand.append((m, y, x))
    if len(cand) < 4: return None, None
    if len(cand) > MAX_PATCHES:   # spread over the page: every k-th in reading order
        cand = [cand[int(i * len(cand) / MAX_PATCHES)] for i in range(MAX_PATCHES)]
    out = np.stack([v[y:y + P, x:x + P] for _, y, x in cand]).astype(np.float32)
    return out, f
