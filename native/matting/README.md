# Model of the background removal

`export_birefnet.py` makes `birefnet-lite-768.onnx`, which `BackgroundModelComponent` in `src/Beutl.Matting` downloads when a background is first removed. It is BiRefNet lite from [ZhengPeng7/BiRefNet](https://github.com/ZhengPeng7/BiRefNet) (MIT, for the code and for the weights), at a pinned revision. Nothing is trained here.

Why Beutl does not use a file that others have exported:

- **Memory:** they write the deformable convolution with `GatherND`, which takes 49 times the memory of its input for a kernel of 7 x 7. An integrated graphics card fails with it. The script samples one point of the kernel after the other, with the same result.
- **Size of the picture:** the model looks at 768 x 768 pixels instead of 1024 x 1024, which takes half the time. Smaller ones miss people that are small in the frame.
- **Size of the file:** the weights are stored with 16 bits, and become 32 bits when the file is loaded.

## Making it again

```bash
python3.12 -m venv venv && venv/bin/pip install -r requirements.txt
venv/bin/python export_birefnet.py birefnet-lite-768.onnx
```

It prints how far the result is from the original, and the size and the checksum for `BackgroundModelComponent`. A model that finds something else than the last one also needs a new name in `MatteModelNames`: the mattes in projects are kept by that name, and those of two models should not meet in one video.

To try a file before it is published, set `BEUTL_MATTING_MODELS` to its folder.

## Publishing

The files are assets of the release `matting-models-<n>` of this repository. A published release cannot be changed, so a new model is a new release. `BackgroundModelComponent` names it: change `Version`, `Url`, `Size` and `Sha256` together.

Publish it as a **pre-release**. A full release would be registered as a version of Beutl (`reflect-release.yml`), and offered as the latest one. `publish-nuget.yml` starts for a pre-release as well, finds no package in it, and fails without publishing anything.

```bash
gh release create matting-models-<n> birefnet-lite-768.onnx --prerelease --latest=false --notes-file notes.md
```

The notes have the source, the checksum and the license of the model.
