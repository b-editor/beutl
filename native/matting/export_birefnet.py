"""Exports BiRefNet lite to the ONNX file that Beutl's background removal downloads. See README.md."""

import argparse
import hashlib
import importlib.util
import pathlib
import sys
import urllib.request

import numpy as np
import onnx
import onnxruntime
import torch
import torch.nn.functional as F
from onnx import TensorProto, helper, numpy_helper
from safetensors.torch import load_file

SOURCE = "https://huggingface.co/ZhengPeng7/BiRefNet_lite/resolve/2ae66b9b0d60c56f52edeb37328a1fa5e425bfcc/"
FILES = {
    "birefnet.py": "af8568b5be406bf4d2a68a7ed6d72e40f73b37a1fb6fc9ebd71b5b3cbcd069c9",
    "BiRefNet_config.py": "e7b8c2a74f6cea6a59553d517f71d47f2c1d90e670a13416af17c25fe2f3dc52",
    "model.safetensors": "4417d89795250e698c3cb0ae8df15743810065f646f48a694fdfa7ca052d0815",
}
SIDE = 768


def download(folder):
    folder.mkdir(parents=True, exist_ok=True)
    for name, sha256 in FILES.items():
        path = folder / name
        if not path.exists():
            urllib.request.urlretrieve(SOURCE + name, path)
        if hashlib.sha256(path.read_bytes()).hexdigest() != sha256:
            raise SystemExit(f"{path} is not the pinned file")


def load_module(folder):
    # The model's file imports its configuration relatively, so both have to be in a package.
    spec = importlib.util.spec_from_file_location("birefnet_lite", folder / "BiRefNet_config.py", submodule_search_locations=[str(folder)])
    package = importlib.util.module_from_spec(spec)
    sys.modules["birefnet_lite"] = package
    spec.loader.exec_module(package)
    return importlib.import_module("birefnet_lite.birefnet"), package.BiRefNetConfig


def deform_conv2d(input, offset, weight, bias=None, stride=(1, 1), padding=(0, 0), dilation=(1, 1), mask=None):
    """torchvision.ops.deform_conv2d for what the model asks of it, one point of the kernel after the other.

    The usual way to write it in ONNX gathers the samples of all points at once. For a kernel of 7 x 7 that takes 49 times the memory of
    the input, more than an integrated graphics card has.
    """
    # Numbers, so that the exported graph has fixed sizes.
    height, width = (int(side) for side in input.shape[2:])
    kernel_height, kernel_width = (int(side) for side in weight.shape[2:])
    pad = padding if isinstance(padding, int) else padding[0]
    rows = torch.arange(height, dtype=input.dtype).view(1, height, 1)
    columns = torch.arange(width, dtype=input.dtype).view(1, 1, width)
    result = None
    for point in range(kernel_height * kernel_width):
        row, column = divmod(point, kernel_width)
        y = rows + (row - pad) + offset[:, 2 * point]
        x = columns + (column - pad) + offset[:, 2 * point + 1]
        grid = torch.stack((x * (2 / (width - 1)) - 1, y * (2 / (height - 1)) - 1), -1)
        sample = F.grid_sample(input, grid, mode="bilinear", padding_mode="zeros", align_corners=True) * mask[:, point : point + 1]
        part = F.conv2d(sample, weight[:, :, row, column][..., None, None])
        result = part if result is None else result + part
    return result if bias is None else result + bias.view(1, -1, 1, 1)


class Matte(torch.nn.Module):
    def __init__(self, model):
        super().__init__()
        self.model = model

    def forward(self, image):
        return self.model(image)[-1].sigmoid()


def draw_ball():
    """A picture with a subject, since every version of the model agrees that there is none in noise."""
    y, x = np.mgrid[0:SIDE, 0:SIDE] / SIDE - 0.5
    inside = (x**2 + y**2 < 0.09)[None]
    light = np.clip(1 - 2 * np.hypot(x + 0.1, y + 0.1), 0, 1)
    ball = np.stack((0.2 + 0.8 * light, 0.1 + 0.3 * light, 0.1 + 0.2 * light))
    ground = np.stack((0.55 + 0.2 * y, 0.6 + 0.2 * y, 0.65 + 0.2 * y))
    picture = np.where(inside, ball, ground)
    mean, deviation = np.array([0.485, 0.456, 0.406]), np.array([0.229, 0.224, 0.225])
    return torch.from_numpy(((picture - mean[:, None, None]) / deviation[:, None, None])[None].astype(np.float32))


def halve(model):
    """Stores the weights with 16 bits. They become 32 bits again when the file is loaded, so the model runs as before."""
    casts, weights = [], []
    for weight in model.graph.initializer:
        values = numpy_helper.to_array(weight)
        if weight.data_type != TensorProto.FLOAT or values.size < 1024 or np.abs(values).max() > np.finfo(np.float16).max:
            weights.append(weight)
            continue
        weights.append(numpy_helper.from_array(values.astype(np.float16), weight.name + "_16"))
        casts.append(helper.make_node("Cast", [weight.name + "_16"], [weight.name], name=weight.name + "_cast", to=TensorProto.FLOAT))
    nodes = casts + list(model.graph.node)
    del model.graph.initializer[:]
    del model.graph.node[:]
    model.graph.initializer.extend(weights)
    model.graph.node.extend(nodes)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=pathlib.Path)
    parser.add_argument("--work", type=pathlib.Path, default=pathlib.Path("work"), help="where the downloaded files are kept")
    arguments = parser.parse_args()

    source = arguments.work / "birefnet_lite"
    download(source)
    module, configuration = load_module(source)
    model = module.BiRefNet(bb_pretrained=False, config=configuration(bb_pretrained=False))
    model.load_state_dict(load_file(source / "model.safetensors"))
    model = Matte(model.eval().float())

    image = draw_ball()
    with torch.no_grad():
        expected = model(image)
        print(f"the ball is {(expected > 0.5).float().mean() * 100:.1f} % of the picture; it was drawn as {np.pi * 9:.1f} %")
        module.deform_conv2d = deform_conv2d
        print(f"after the rewritten convolution: {(model(image) - expected).abs().max():.1e}")
        arguments.output.parent.mkdir(parents=True, exist_ok=True)
        torch.onnx.export(
            model, (image,), arguments.output, opset_version=17, input_names=["image"], output_names=["alpha"], dynamo=False)

    exported = onnx.load(arguments.output)
    halve(exported)
    exported.doc_string = "BiRefNet lite by Peng Zheng et al., MIT License, https://github.com/ZhengPeng7/BiRefNet"
    onnx.save(exported, arguments.output)
    session = onnxruntime.InferenceSession(arguments.output, providers=["CPUExecutionProvider"])
    actual = session.run(None, {"image": image.numpy()})[0]
    print(f"in ONNX Runtime with halved weights: {np.abs(actual - expected.numpy()).max():.1e}")
    data = arguments.output.read_bytes()
    print(f"Size = {len(data)}\nSha256 = {hashlib.sha256(data).hexdigest()}")


if __name__ == "__main__":
    main()
