# Models of the background removal and the frame interpolation

## BiRefNet, which finds the edges

`export_birefnet.py` makes `birefnet-lite-768.onnx`, which `BackgroundModelComponent` in `src/Beutl.Matting` downloads when a background is first removed. It is BiRefNet lite from [ZhengPeng7/BiRefNet](https://github.com/ZhengPeng7/BiRefNet) (MIT, for the code and for the weights), at a pinned revision. Nothing is trained here.

Why Beutl does not use a file that others have exported:

- **Memory:** they write the deformable convolution with `GatherND`, which takes 49 times the memory of its input for a kernel of 7 x 7. An integrated graphics card fails with it. The script samples one point of the kernel after the other, with the same result.
- **Size of the picture:** the model looks at 768 x 768 pixels instead of 1024 x 1024, which takes half the time. Smaller ones miss people that are small in the frame.
- **Size of the file:** the weights are stored with 16 bits, and become 32 bits when the file is loaded.

### Making it again

```bash
python3.12 -m venv venv && venv/bin/pip install -r requirements.txt
venv/bin/python export_birefnet.py birefnet-lite-768.onnx
```

It prints how far the result is from the original, and the size and the checksum for `BackgroundModelComponent`. A model that finds something else than the last one also needs a new name in `MatteModelNames`: the mattes in projects are kept by that name, and those of two models should not meet in one video.

To try a file before it is published, set `BEUTL_MATTING_MODELS` to its folder.

### Publishing

The files are assets of the release `matting-models-<n>` of this repository. A published release cannot be changed, so a new model is a new release. `BackgroundModelComponent` names it: change `Version`, `Url`, `Size` and `Sha256` together.

Publish it as a **pre-release**. A full release would be registered as a version of Beutl (`reflect-release.yml`), and offered as the latest one. `publish-nuget.yml` starts for a pre-release as well, finds no package in it, and fails without publishing anything.

```bash
gh release create matting-models-<n> birefnet-lite-768.onnx --prerelease --latest=false --notes-file notes.md
```

The notes have the source, the checksum and the license of the model.

## EdgeTAM, which follows picked subjects

`export_edgetam.py` makes the four files that `SubjectTrackerComponent` downloads when subjects are first picked. They are [EdgeTAM](https://github.com/facebookresearch/EdgeTAM) by Meta (Apache-2.0, for the code and for the weights). The pinned weights are those of the original in the layout of transformers, tensor for tensor. Nothing is trained here.

| File | What it does |
| --- | --- |
| `edgetam-encoder.onnx` | Looks at a frame once, for everything below |
| `edgetam-click.onnx` | Finds the subject that the clicks on a frame pick: three candidates, and whether it is there. The clicks are applied one after the other, and each gets the mask before, as SAM 2 refines: without it, a click that takes a part away often leaves it |
| `edgetam-remember.onnx` | Turns a frame and the mask of the subject on it into what the tracker remembers |
| `edgetam-follow.onnx` | Finds the subject on the next frame from what is remembered |

The tracker keeps the picked frame and the last 6 frames in its memory, and 16 pointers that stand for the subject. `SubjectTracker` in `src/Beutl.Matting` holds them. The pictures are 1024 x 1024, and the masks 256 x 256 logits.

- **One copy of each table:** the exporter writes the rotary tables of the memory attention out wherever they are used. The script keeps one, and reshapes it where another shape is needed.
- **Shapes:** what the code asks for while it runs is worked out once, so that only the number of clicks changes the shapes, for DirectML.
- **Size:** 53 MB, with 16-bit weights as above.

```bash
venv/bin/python export_edgetam.py out
```

To try the files before they are published, put them in the folder that `BEUTL_MATTING_MODELS` names. They are assets of the release `matting-models-2`, published like the model above, and `SubjectTrackerComponent` names it: change `Version`, the URLs, `Size` and `Sha256` of all four together. A file that finds something else than the last one also needs a new name in `MatteModelNames`, by which the tracks in projects are kept.

## RIFE, which follows the motion between two frames

`export_rife.py` makes `rife-4.25.onnx`, which `RifeComponent` downloads when a slow video is first interpolated with the optical flow, on Windows, Linux, and Macs without Apple's own frame interpolation. It is version 4.25 of [Practical-RIFE](https://github.com/hzwer/Practical-RIFE) (MIT, for the code and for the weights), at pinned checksums. The authors publish it on Google Drive only. Nothing is trained here.

Beutl does not take the finished frame from the model, as the exports of others give it, but the motion:

| Output | What it is |
| --- | --- |
| `flow` | How far each point moves from the frame before and from the frame after to the moment between them, in pixels, at an eighth of the size |
| `mask` | How much of the frame before is seen at each point, and the rest of the frame after, at a quarter of the size |

- **Quality:** Beutl moves the frames of the video itself (`FrameWarp`), with all their pixels and bits. The model looks at pictures of at most 1280 pixels, however large the video is, and HDR stays HDR.
- **Size of the project:** the motion of one moment takes about 60 KB, and a finished frame in 4K several MB.
- **Any size of picture:** both sides are multiples of 64, and one file serves all of them.

```bash
venv/bin/python export_rife.py rife-4.25.onnx
```

It moves a disk between two pictures, and prints how far the model says that it moves, how far the file is from the original, and its size and checksum. The file comes out the same each time.

To try the file before it is published, put it in the folder that `BEUTL_MATTING_MODELS` names. On a Mac that has Apple's function, `BEUTL_INTERPOLATION_MODEL=1` uses the model in its place. It is an asset of the release `matting-models-3`, published like the models above, and `RifeComponent` names it: change `Version`, `Url`, `Size` and `Sha256` together. A file that finds something else than the last one also needs a new name for the files in projects (`FrameInterpolationService`).
