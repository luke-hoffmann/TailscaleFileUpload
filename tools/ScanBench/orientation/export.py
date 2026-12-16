"""model.pkl -> page_orientation.onnx (input x [N,1,64,64], output s [N,1]); checks it against JAX."""
import sys, pickle, numpy as np, onnx
from onnx import helper as h, TensorProto as T, numpy_helper as nh
params = pickle.load(open(sys.argv[1], 'rb')); out = sys.argv[2]
nodes, inits = [], []
x = 'x'
for i in range(5):
    w, b = params[i]
    inits += [nh.from_array(w.astype(np.float32), f'w{i}'), nh.from_array(b.astype(np.float32), f'b{i}')]
    nodes.append(h.make_node('Conv', [x, f'w{i}', f'b{i}'], [f'c{i}'], kernel_shape=[3, 3], pads=[1, 1, 1, 1]))
    nodes.append(h.make_node('Relu', [f'c{i}'], [f'r{i}'])); x = f'r{i}'
    if i < 4:
        nodes.append(h.make_node('MaxPool', [x], [f'p{i}'], kernel_shape=[2, 2], strides=[2, 2])); x = f'p{i}'
nodes.append(h.make_node('GlobalAveragePool', [x], ['g']))
nodes.append(h.make_node('Flatten', ['g'], ['fl'], axis=1))
for i, name in ((5, 'd0'), (6, 'd1')):
    w, b = params[i]
    inits += [nh.from_array(w.astype(np.float32), f'w{i}'), nh.from_array(b.astype(np.float32), f'b{i}')]
src = 'fl'
nodes.append(h.make_node('Gemm', ['fl', 'w5', 'b5'], ['d0'], transB=1))
nodes.append(h.make_node('Relu', ['d0'], ['d0r']))
nodes.append(h.make_node('Gemm', ['d0r', 'w6', 'b6'], ['s'], transB=1))
g = h.make_graph(nodes, 'page_orientation', [h.make_tensor_value_info('x', T.FLOAT, ['N', 1, 64, 64])],
                 [h.make_tensor_value_info('s', T.FLOAT, ['N', 1])], inits)
m = h.make_model(g, opset_imports=[h.make_opsetid('', 11)], producer_name='taildrop')
m.ir_version = 6
onnx.checker.check_model(m); onnx.save(m, out)
if len(sys.argv) > 3:
    import onnxruntime as ort, jax.numpy as jnp
    import os; sys.path.insert(0, os.path.dirname(os.path.abspath(__file__))); import train
    xs = np.random.default_rng(1).random((8, 1, 64, 64)).astype(np.float32)
    a = ort.InferenceSession(out).run(None, {'x': xs})[0][:, 0]
    b = np.asarray(train.f([(jnp.asarray(w), jnp.asarray(bb)) for w, bb in params], jnp.asarray(xs)))
    print('max diff', np.abs(a - b).max())
print(out, len(open(out, 'rb').read()), 'bytes')
