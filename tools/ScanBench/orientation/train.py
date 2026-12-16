"""Trains the orientation model on squares from gen.py.

    python train.py 4                          # epochs; writes model.pkl after each
    python export.py model.pkl ../../../Taildrop.Core/Scanning/page_orientation.onnx check

The network scores how upright one 64 x 64 square of ink looks. It is trained on the four turns of each upright
square at once (softmax over the turns, the upright one is the answer), so its answers for the four turns of a
square are always consistent. corpus/ (optional) holds upright pages to check whole-page answers on after each
epoch: real ones are the best test.
"""
import os, sys, glob, time, pickle
import numpy as np, jax, jax.numpy as jnp, optax, cv2
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__))); import prep
CH = [1, 12, 24, 48, 64, 64]
def init(key):
    params = []
    for i in range(5):
        key, k = jax.random.split(key)
        fan = CH[i] * 9
        params.append((jax.random.normal(k, (CH[i + 1], CH[i], 3, 3)) * np.sqrt(2 / fan), jnp.zeros(CH[i + 1])))
    key, k1, k2 = jax.random.split(key, 3)
    params.append((jax.random.normal(k1, (32, 64)) * np.sqrt(2 / 64), jnp.zeros(32)))
    params.append((jax.random.normal(k2, (1, 32)) * np.sqrt(1 / 32), jnp.zeros(1)))
    return params
def f(params, x):  # x [N,1,64,64] -> [N]
    for i in range(5):
        w, b = params[i]
        x = jax.lax.conv_general_dilated(x, w, (1, 1), ((1, 1), (1, 1)), dimension_numbers=('NCHW', 'OIHW', 'NCHW'))
        x = jax.nn.relu(x + b[None, :, None, None])
        if i < 4: x = jax.lax.reduce_window(x, -jnp.inf, jax.lax.max, (1, 1, 2, 2), (1, 1, 2, 2), 'VALID')
    x = x.mean(axis=(2, 3))
    w, b = params[5]; x = jax.nn.relu(x @ w.T + b)
    w, b = params[6]; return (x @ w.T + b)[:, 0]
def rots(u):  # u [N,64,64] -> [N,4,64,64]: j quarter turns counter-clockwise (np.rot90 = CCW)
    return jnp.stack([jnp.rot90(u, j, axes=(1, 2)) for j in range(4)], 1)
def logits(params, u):
    n = u.shape[0]; r = rots(u).reshape(n * 4, 1, 64, 64)
    return f(params, r).reshape(n, 4)
def loss(params, u):
    return -jax.nn.log_softmax(logits(params, u))[:, 0].mean()
@jax.jit
def step(params, opt, u):
    l, g = jax.value_and_grad(loss)(params, u)
    upd, opt = tx.update(g, opt, params)
    return optax.apply_updates(params, upd), opt, l
pred = jax.jit(logits)

def page_turn(params, gray):
    """Clockwise turn (0/90/180/270) that makes the page upright, and the confidence margin."""
    p, _ = prep.patches(gray)
    if p is None: return 0, 0.0, 0
    lp = np.asarray(jax.nn.log_softmax(pred(params, jnp.asarray(p)))).sum(0)  # j CCW quarter turns
    j = int(lp.argmax()); srt = np.sort(lp)
    return (360 - 90 * j) % 360, float(srt[-1] - srt[-2]), len(p)

ROT = {90: cv2.ROTATE_90_CLOCKWISE, 180: cv2.ROTATE_180, 270: cv2.ROTATE_90_COUNTERCLOCKWISE}
def eval_corpus(params, verbose=False):
    res = {}
    for fn in sorted(glob.glob('corpus/*')):
        kind = fn.split('/')[-1].split('-')[0]; g = cv2.imread(fn, 0)
        for r in (0, 90, 180, 270):
            im = g if r == 0 else cv2.rotate(g, ROT[r])
            t, m, n = page_turn(params, im)
            s = res.setdefault(kind, [0, 0]); s[0] += 1; s[1] += t == (360 - r) % 360
            if verbose and t != (360 - r) % 360: print('  wrong', fn, r, t, round(m, 2), n)
    return {k: f'{v[1]}/{v[0]}' for k, v in res.items()}

if __name__ == '__main__':
    epochs = int(sys.argv[1])
    d = np.load('data-train.npz'); X = d['X']; v = np.load('data-val.npz'); XV = v['X'][:8000]
    params = init(jax.random.PRNGKey(0))
    steps = epochs * (len(X) // 128)
    tx = optax.adamw(optax.cosine_onecycle_schedule(steps, 2e-3), weight_decay=1e-4)
    opt = tx.init(params); rng = np.random.default_rng(0); t0 = time.time(); k = 0
    for ep in range(epochs):
        idx = rng.permutation(len(X)); ls = []
        for i in range(0, len(idx) - 127, 128):
            u = X[idx[i:i + 128]].astype(np.float32) / 255
            u = u * rng.uniform(0.6, 1.0, (len(u), 1, 1)).astype(np.float32)   # ink strength
            params, opt, l = step(params, opt, jnp.asarray(u)); ls.append(float(l)); k += 1
            if k % 300 == 0: print(f'ep {ep} step {k}/{steps} loss {np.mean(ls[-300:]):.3f} {time.time() - t0:.0f}s', flush=True)
        acc = np.mean(np.concatenate([np.asarray(pred(params, jnp.asarray(XV[i:i + 512].astype(np.float32) / 255))).argmax(1) == 0 for i in range(0, len(XV), 512)]))
        print(f'== epoch {ep}: val patch acc {acc:.3f}  pages {eval_corpus(params)}', flush=True)
        pickle.dump([(np.asarray(w), np.asarray(b)) for w, b in params], open('model.pkl', 'wb'))
    eval_corpus(params, verbose=True)
