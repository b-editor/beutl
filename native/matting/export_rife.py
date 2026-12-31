"""Exports RIFE to the ONNX file that Beutl's frame interpolation downloads. See README.md."""

import argparse
import hashlib
import io
import pathlib
import sys
import types
import urllib.request
import zipfile

import numpy as np
import onnx
import onnxruntime
import torch
import torch.nn.functional as F

from export_birefnet import halve

# "4.25" in the list of https://github.com/hzwer/Practical-RIFE, which has the models on Google Drive only.
SOURCE = "https://drive.usercontent.google.com/download?id=1ZKjcbmt1hypiFprJPIKW0Tt0lr_2i7bg&export=download&confirm=t"
FILES = {
    "IFNet_HDv3.py": "655b4c772b037967b86c2dd31c8fa3b5323b79dd9a0e0088708d89149bbc8a32",
    "flownet.pkl": "6615790efd627772917205db291f51cd392528a157ecbb2ecaeec3bff8eb6de2",
}
# How much smaller than the pictures the motion and the mask are: finer than this, the finished frames are no nearer to the real ones.
FLOW_STEP = 8
MASK_STEP = 4


def download(folder):
    folder.mkdir(parents=True, exist_ok=True)
    if not all((folder / name).exists() for name in FILES):
        with urllib.request.urlopen(SOURCE) as response:
            archive = zipfile.ZipFile(io.BytesIO(response.read()))
        for name in FILES:
            (folder / name).write_bytes(archive.read("train_log/" + name))
    for name, sha256 in FILES.items():
        if hashlib.sha256((folder / name).read_bytes()).hexdigest() != sha256:
            raise SystemExit(f"{folder / name} is not the pinned file")


def warp(picture, flow):
    """The original keeps a grid for each size that it has seen, which a graph cannot. One grid serves every call here."""
    height, width = picture.shape[2], picture.shape[3]
    moved = torch.cat((flow[:, 0:1] * (2 / (width - 1)), flow[:, 1:2] * (2 / (height - 1))), 1)
    return F.grid_sample(picture, (Motion.grid + moved).permute(0, 2, 3, 1), mode="bilinear", padding_mode="border", align_corners=True)


class Motion(torch.nn.Module):
    """Gives how the two pictures move towards the time between them, and how much of the first one is seen, not the finished frame.

    Beutl moves the frames of the video itself: with all of their pixels and bits, however small the pictures are that the model looks at.
    """

    grid = None

    def __init__(self, network):
        super().__init__()
        self.network = network

    def forward(self, before, after, time):
        height, width = before.shape[2], before.shape[3]
        rows = torch.linspace(-1, 1, height).view(1, 1, height, 1).expand(1, 1, height, width)
        columns = torch.linspace(-1, 1, width).view(1, 1, 1, width).expand(1, 1, height, width)
        Motion.grid = torch.cat((columns, rows), 1)
        flows, mask, _ = self.network(torch.cat((before, after), 1), time, [16, 8, 4, 2, 1])
        return F.avg_pool2d(flows[-1], FLOW_STEP), F.avg_pool2d(torch.sigmoid(mask), MASK_STEP)


def load(folder):
    package, layer = types.ModuleType("model"), types.ModuleType("model.warplayer")
    layer.warp = warp
    sys.modules.update({"model": package, "model.warplayer": layer})
    sys.path.insert(0, str(folder))
    from IFNet_HDv3 import IFNet

    network = IFNet()
    weights = torch.load(folder / "flownet.pkl", map_location="cpu", weights_only=True)
    # What is only there for the training stays out.
    names = network.state_dict().keys()
    network.load_state_dict({name.removeprefix("module."): value for name, value in weights.items() if name.removeprefix("module.") in names})
    return Motion(network.eval().float())


def draw(offset, height, width):
    """A disk with a pattern over a ground with another one, moved to the right by offset."""
    y, x = np.mgrid[0:height, 0:width].astype(np.float32)
    ground = np.stack([0.5 + 0.2 * np.sin(x * 0.05 + c) * np.cos(y * 0.04 + c) for c in range(3)])
    inside = (x - width / 2 - offset) ** 2 + (y - height / 2) ** 2 < (height / 5) ** 2
    disk = np.stack([0.5 + 0.4 * np.sin((x - offset) * 0.11 + c) * np.sin(y * 0.09) for c in range(3)])
    return torch.from_numpy(np.where(inside, disk, ground).astype(np.float32))[None]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=pathlib.Path)
    parser.add_argument("--work", type=pathlib.Path, default=pathlib.Path("work"), help="where the downloaded files are kept")
    arguments = parser.parse_args()

    source = arguments.work / "rife"
    download(source)
    model = load(source)

    time = torch.full((1, 1, 1, 1), 0.25)
    arguments.output.parent.mkdir(parents=True, exist_ok=True)
    with torch.no_grad():
        torch.onnx.export(
            model, (draw(0, 256, 320), draw(24, 256, 320), time), arguments.output, opset_version=17, dynamo=False,
            input_names=["before", "after", "time"], output_names=["flow", "mask"],
            dynamic_axes={"before": {2: "height", 3: "width"}, "after": {2: "height", 3: "width"},
                          "flow": {2: "flow_rows", 3: "flow_columns"}, "mask": {2: "mask_rows", 3: "mask_columns"}})

    exported = onnx.load(arguments.output)
    halve(exported)
    exported.doc_string = "RIFE 4.25 by Zhewei Huang et al., MIT License, https://github.com/hzwer/Practical-RIFE"
    onnx.save(exported, arguments.output)

    # Another size than the one that it was exported with.
    before, after = draw(0, 384, 640), draw(24, 384, 640)
    with torch.no_grad():
        flow, mask = model(before, after, time)
    session = onnxruntime.InferenceSession(arguments.output, providers=["CPUExecutionProvider"])
    actual = session.run(None, {"before": before.numpy(), "after": after.numpy(), "time": time.numpy()})
    row, column = 384 // 2 // FLOW_STEP, 640 // 2 // FLOW_STEP
    print(f"the disk moves by {24 * 0.25:.1f} and {-24 * 0.75:.1f} pixels; found: {-actual[0][0, 0, row, column]:.1f} and {-actual[0][0, 2, row, column]:.1f}")
    print(f"in ONNX Runtime with halved weights: {np.abs(actual[0] - flow.numpy()).max():.1e} pixels, {np.abs(actual[1] - mask.numpy()).max():.1e}")
    data = arguments.output.read_bytes()
    print(f"Size = {len(data)}\nSha256 = {hashlib.sha256(data).hexdigest()}")


if __name__ == "__main__":
    main()
