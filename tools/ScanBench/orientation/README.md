# Page orientation model

`Taildrop.Core/Scanning/page_orientation.onnx` turns scans so their text is upright (`PageOrientation.cs`). It is a
small CNN (about 80k weights) that scores how upright a 64 x 64 square of ink looks; a page sums the evidence of up
to 64 squares in each of its four turns. Squares are cut at a fixed text size (characters about 12 px), so the
network sees letters, not page layout, and works for print and handwriting alike.

Requirements: Python 3 with `numpy opencv-python-headless pillow "jax[cpu]" optax onnx` (`onnxruntime` for the
export check). Runs on a CPU.

```bash
./fetch_fonts.sh                              # 73 handwriting fonts from Google Fonts into fonts/
python gen.py data-train.npz 4000 1000        # ~240k squares from 4000 pages (2 min on 4 cores)
python gen.py data-val.npz 400 900000
python train.py 4                             # ~90 min on 4 cores; prints page accuracy on corpus/ each epoch
python export.py model.pkl ../../../Taildrop.Core/Scanning/page_orientation.onnx check
```

`gen.py` renders pages in the system's print fonts and the handwriting fonts: sentences, lists, maths with
superscripts and fractions, boxed answers, ruled paper, slant, uneven light, show-through from the back of the
sheet, blur and JPEG. `corpus/` can hold upright real pages (not committed) to check against after each epoch.

`prep.py` and `PageOrientation.cs` must stay identical: the C# side is checked against it to 3 decimals.
Data, fonts, `model.pkl` and `corpus/` are not committed. The shipped model is the checkpoint after 3 of the 4
epochs (93% of single squares right, every test page right); `model.pkl` is saved after each epoch.
