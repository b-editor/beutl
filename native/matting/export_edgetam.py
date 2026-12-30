"""Exports EdgeTAM to the four ONNX files that Beutl's background removal follows picked subjects with. See README.md."""

import argparse
import hashlib
import pathlib
import urllib.request

import numpy as np
import onnx
import onnxruntime
import torch
import torch.nn.functional as F
from onnx import helper, numpy_helper
from transformers import EdgeTamVideoModel

from export_birefnet import halve

# The weights of https://huggingface.co/facebook/EdgeTAM (edgetam.pt, sha256 ed2d4850b879...) in the layout of transformers. Every tensor
# is the same; two that the original holds together (to_kv, the four point embeddings) are apart or in one here.
SOURCE = "https://huggingface.co/yonigozlan/EdgeTAM-hf/resolve/c266ce53b3fc00f0f495b583f6a116c4e57f53bb/"
FILES = {
    "config.json": "0827d003132f67efc496928f4fe5dd4125fcac518950c4eabe1d1f85e245c82a",
    "model.safetensors": "8858f8e4757b0b96dab8763f296ecffd845efbbbf698f64163cfa20a63d5fff4",
}
# The side of the picture that the model looks at, of its masks, and of its features.
SIDE = 1024
MASK_SIDE = 256
GRID = 64
# The frames that the tracker remembers, the picked one among them, and the pointers of the subject that it keeps.
MEMORIES = 7
POINTERS = 16
# The logits of a mask where the subject is not there.
NO_OBJECT = -1024.0


def download(folder):
    folder.mkdir(parents=True, exist_ok=True)
    for name, sha256 in FILES.items():
        path = folder / name
        if not path.exists():
            urllib.request.urlretrieve(SOURCE + name, path)
        if hashlib.sha256(path.read_bytes()).hexdigest() != sha256:
            raise SystemExit(f"{path} is not the pinned file")


def decode(model, high0, high1, features, points, labels, prior=None, has_prior=None):
    """The mask decoder for one subject: three candidates, how good each one is, what stands for each in the memory, and whether
    the subject is there at all. Features have the embedding of a frame without memory or the memory already in them. Prior is the
    mask that the clicks before made, which a later click corrects rather than replaces."""
    sparse, dense = model.prompt_encoder(input_points=points, input_labels=labels, input_boxes=None, input_masks=None)
    if prior is not None:
        # Clamped as SAM 2 clamps the logits that it feeds back.
        fed = model.prompt_encoder.mask_embed(torch.clamp(prior, -32, 32))
        dense = torch.where(has_prior.reshape(1, 1, 1, 1) > 0.5, fed, dense)
    masks, scores, tokens, presence = model.mask_decoder(
        image_embeddings=features,
        image_positional_embeddings=model.get_image_wide_positional_embeddings(),
        sparse_prompt_embeddings=sparse,
        dense_prompt_embeddings=dense,
        multimask_output=True,
        high_resolution_features=[high0, high1],
    )
    there = (presence > 0).to(features.dtype)
    masks = torch.where(there.reshape(1, 1, 1, 1, 1) > 0, masks, torch.full_like(masks, NO_OBJECT))
    share = there.reshape(1, 1, 1, 1)
    pointers = share * model.object_pointer_proj(tokens) + (1 - share) * model.no_object_pointer
    return masks.reshape(1, 3, MASK_SIDE, MASK_SIDE), scores.reshape(1, 3), pointers.reshape(1, 3, 256), presence.reshape(1)


class Encoder(torch.nn.Module):
    def __init__(self, model):
        super().__init__()
        self.model = model

    def forward(self, image):
        high0, high1, features = self.model.vision_encoder(image).fpn_hidden_states
        return self.model.mask_decoder.conv_s0(high0), self.model.mask_decoder.conv_s1(high1), features


class Click(torch.nn.Module):
    """The subject that the clicks on one frame pick. The clicks are applied one after the other, each with the mask before."""

    def __init__(self, model):
        super().__init__()
        self.model = model

    def forward(self, high0, high1, features, points, labels, prior, has_prior):
        features = features + self.model.no_memory_embedding.reshape(1, 256, 1, 1)
        return decode(self.model, high0, high1, features, points, labels, prior, has_prior)


class Remember(torch.nn.Module):
    """What a frame and the mask of the subject on it leave in the memory."""

    def __init__(self, model):
        super().__init__()
        self.model = model

    def forward(self, features, mask, clicked):
        high = F.interpolate(mask, size=(SIDE, SIDE), mode="bilinear", align_corners=False)
        # A mask that clicks made counts as yes or no, one that was followed as how sure the model is.
        shown = torch.where(clicked > 0.5, (high > 0).to(high.dtype), torch.sigmoid(high))
        shown = shown * self.model.config.sigmoid_scale_for_mem_enc + self.model.config.sigmoid_bias_for_mem_enc
        memory, position = self.model.memory_encoder(features, shown)
        memory, _ = self.model.spatial_perceiver(memory, position)
        return memory


class Follow(torch.nn.Module):
    """The subject on another frame, by what was remembered of it: the picked frame first, then the frames before this one in
    the order they were followed."""

    def __init__(self, model, position, memory_position):
        super().__init__()
        self.model = model
        self.register_buffer("position", position)
        self.register_buffer("memory_position", memory_position)

    def forward(self, high0, high1, features, memories, memory_pointers):
        query = features.flatten(2).permute(2, 0, 1)
        memory = torch.cat([memories.reshape(MEMORIES * 512, 1, 64), memory_pointers.reshape(POINTERS * 4, 1, 64)], 0)
        seen = self.model.memory_attention(
            current_vision_features=query,
            current_vision_position_embeddings=self.position,
            memory=memory,
            memory_posision_embeddings=self.memory_position,
            num_object_pointer_tokens=POINTERS * 4,
            num_spatial_memory_tokens=MEMORIES,
        )
        seen = seen.reshape(GRID * GRID, 256).permute(1, 0).reshape(1, 256, GRID, GRID)
        points = torch.zeros(1, 1, 1, 2)
        labels = -torch.ones(1, 1, 1, dtype=torch.int64)
        return decode(self.model, high0, high1, seen, points, labels)


def positions(model):
    """The positions of a frame and of the memory, which are the same for every picture."""
    embeddings = model.get_image_features(torch.zeros(1, 3, SIDE, SIDE)).fpn_position_encoding
    _, memory = model.memory_encoder(torch.zeros(1, 256, GRID, GRID), torch.zeros(1, 1, SIDE, SIDE))
    _, memory = model.spatial_perceiver(torch.zeros(1, 64, GRID, GRID), memory)
    spatial = memory.reshape(512, 1, 64)
    # The picked frame has the last of the temporal encodings, and the newest of the others the first.
    order = [0] + list(range(MEMORIES - 1, 0, -1))
    temporal = [spatial + model.memory_temporal_positional_encoding[place - 1].reshape(1, 1, 64) for place in order]
    # The pointers have no position.
    return embeddings[-1].clone(), torch.cat(temporal + [torch.zeros(POINTERS * 4, 1, 64)], 0).clone()


def draw_balls():
    """Two frames with a subject that moves, since noise has none. Returns the pictures and the masks of the drawn balls."""
    y, x = np.mgrid[0:SIDE, 0:SIDE] / SIDE
    pictures, masks = [], []
    for center in (0.4, 0.47):
        inside = (x - center) ** 2 + (y - 0.5) ** 2 < 0.04
        light = np.clip(1 - 3 * np.hypot(x - center + 0.07, y - 0.43), 0, 1)
        ball = np.stack((0.2 + 0.8 * light, 0.1 + 0.3 * light, 0.1 + 0.2 * light))
        ground = np.stack((0.45 + 0.2 * y, 0.55 + 0.2 * y, 0.65 + 0.2 * x))
        picture = np.where(inside[None], ball, ground)
        mean, deviation = np.array([0.485, 0.456, 0.406]), np.array([0.229, 0.224, 0.225])
        pictures.append(torch.from_numpy(((picture - mean[:, None, None]) / deviation[:, None, None])[None].astype(np.float32)))
        masks.append(inside)
    return pictures, masks


def overlap(logits, truth):
    """The share of the pixels of both that are in both, of a mask of the model and a drawn one."""
    shown = F.interpolate(torch.as_tensor(logits).reshape(1, 1, MASK_SIDE, MASK_SIDE), size=truth.shape, mode="bilinear")[0, 0].numpy() > 0
    return (shown & truth).sum() / max(1, (shown | truth).sum())


def fold(path):
    """Works out the sizes that the code asks for while it runs. They are the same for every picture, so the graph gets them as
    constants, and DirectML is left with no shape that it learns only then. What depends on the number of clicks stays."""
    model = onnx.load(path)
    while True:
        inferred = onnx.shape_inference.infer_shapes(model, data_prop=True)
        sizes = {
            value.name: [dim.dim_value for dim in value.type.tensor_type.shape.dim]
            for value in [*inferred.graph.value_info, *inferred.graph.input]
            if all(dim.HasField("dim_value") for dim in value.type.tensor_type.shape.dim)
        }
        sizes.update({weight.name: list(weight.dims) for weight in model.graph.initializer})
        nodes, folded = [], 0
        for node in model.graph.node:
            if node.op_type == "Shape" and node.input[0] in sizes:
                bounds = {attribute.name: attribute.i for attribute in node.attribute}
                size = sizes[node.input[0]][bounds.get("start", 0) : bounds.get("end")]
                model.graph.initializer.append(numpy_helper.from_array(np.array(size, np.int64), node.output[0]))
                folded += 1
            else:
                nodes.append(node)
        del model.graph.node[:]
        model.graph.node.extend(nodes)
        # ONNX Runtime folds what depends on constants alone now.
        options = onnxruntime.SessionOptions()
        options.graph_optimization_level = onnxruntime.GraphOptimizationLevel.ORT_ENABLE_BASIC
        options.optimized_model_filepath = str(path)
        options.log_severity_level = 3
        onnxruntime.InferenceSession(model.SerializeToString(), options, providers=["CPUExecutionProvider"])
        model = onnx.load(path)
        if folded == 0:
            return model


def deduplicate(model):
    """Keeps one copy of each constant. The exporter writes the rotary tables out wherever they are used, in more than one shape."""
    graph = model.graph
    nodes = []
    for node in graph.node:
        if node.op_type == "Constant" and node.attribute[0].name == "value":
            tensor = node.attribute[0].t
            tensor.name = node.output[0]
            graph.initializer.append(tensor)
        else:
            nodes.append(node)
    kept, renamed, weights, reshapes = {}, {}, [], []
    for weight in graph.initializer:
        values = numpy_helper.to_array(weight)
        key = (weight.data_type, values.size, hashlib.sha256(values.tobytes()).digest())
        if key not in kept:
            kept[key] = weight
            weights.append(weight)
        elif list(kept[key].dims) == list(weight.dims):
            renamed[weight.name] = kept[key].name
        elif values.size < 1024:
            weights.append(weight)
        else:
            shape = numpy_helper.from_array(np.array(weight.dims, np.int64), weight.name + "_shape")
            weights.append(shape)
            reshapes.append(helper.make_node("Reshape", [kept[key].name, shape.name], [weight.name], name=weight.name + "_reshape"))
    for node in nodes:
        node.input[:] = [renamed.get(name, name) for name in node.input]
    reshapes = [node for node in reshapes if any(node.output[0] in other.input for other in nodes)]
    nodes = reshapes + nodes
    used = {name for node in nodes for name in node.input}
    del graph.initializer[:]
    del graph.node[:]
    graph.initializer.extend(weight for weight in weights if weight.name in used)
    graph.node.extend(nodes)


def export(module, inputs, names, outputs, path, dynamic=None):
    """Writes the graph with 16-bit weights, and prints how far it is from PyTorch on the given inputs."""
    # The exporter gives a module its mode back afterwards, and a wrapper that was never set would train the model in it.
    module.eval()
    with torch.no_grad():
        expected = module(*inputs)
        expected = expected if isinstance(expected, tuple) else (expected,)
        torch.onnx.export(
            module, inputs, path, opset_version=17, input_names=names, output_names=outputs, dynamic_axes=dynamic,
            do_constant_folding=True, dynamo=False)
    exported = fold(path)
    deduplicate(exported)
    halve(exported)
    exported.doc_string = "EdgeTAM by Meta Platforms, Apache License 2.0, https://github.com/facebookresearch/EdgeTAM"
    onnx.checker.check_model(exported)
    onnx.save(exported, path)

    session = onnxruntime.InferenceSession(path, providers=["CPUExecutionProvider"])
    actual = session.run(None, {name: value.numpy() for name, value in zip(names, inputs) if name in {i.name for i in session.get_inputs()}})
    differences = ", ".join(
        f"{name} {np.abs(a - b.numpy()).max():.1e}" for name, a, b in zip(outputs, actual, expected))
    print(f"{path.name}: largest difference {differences}")
    return actual


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=pathlib.Path, help="the folder of the four files")
    parser.add_argument("--work", type=pathlib.Path, default=pathlib.Path("work"), help="where the downloaded files are kept")
    arguments = parser.parse_args()

    source = arguments.work / "edgetam"
    download(source)
    model = EdgeTamVideoModel.from_pretrained(source, attn_implementation="eager").eval().float()
    if model.occlusion_spatial_embedding_parameter is not None or model.config.enable_temporal_pos_encoding_for_object_pointers:
        raise SystemExit("this model has parts that the graphs leave out")

    arguments.output.mkdir(parents=True, exist_ok=True)
    paths = {name: arguments.output / f"edgetam-{name}.onnx" for name in ("encoder", "click", "remember", "follow")}
    pictures, balls = draw_balls()
    with torch.no_grad():
        position, memory_position = positions(model)
    level = ["high0", "high1", "features"]
    seen = ["masks", "scores", "pointers", "presence"]

    high0, high1, features = export(Encoder(model), (pictures[0],), ["image"], level, paths["encoder"])
    first = tuple(torch.from_numpy(value) for value in (high0, high1, features))
    point = torch.tensor([[[[0.4 * SIDE, 0.5 * SIDE]]]])
    label = torch.ones(1, 1, 1, dtype=torch.int64)
    clicked = level + ["points", "labels", "prior", "has_prior"]
    nothing = (torch.zeros(1, 1, MASK_SIDE, MASK_SIDE), torch.zeros(1))
    masks, scores, pointers, presence = export(
        Click(model), first + (point, label) + nothing, clicked, seen, paths["click"], {"points": {2: "clicks"}, "labels": {2: "clicks"}})
    best = int(np.argmax(scores[0]))
    print(f"the click finds the ball with an overlap of {overlap(masks[0, best], balls[0]):.3f}, presence {presence[0]:.1f}")
    # Another number of clicks than the one the graph was written with, and the mask of the first fed back.
    two = (torch.tensor([[[[0.4 * SIDE, 0.5 * SIDE], [0.1 * SIDE, 0.1 * SIDE]]]]), torch.tensor([[[1, 0]]]))
    two += (torch.from_numpy(masks[:, best : best + 1]), torch.ones(1))
    session = onnxruntime.InferenceSession(paths["click"], providers=["CPUExecutionProvider"])
    actual = session.run(None, dict(zip(clicked, [value.numpy() for value in first + two])))
    with torch.no_grad():
        expected = Click(model).eval()(*first, *two)
    print(f"  with a second click: largest difference {max(np.abs(a - b.numpy()).max() for a, b in zip(actual, expected)):.1e}")

    mask = torch.from_numpy(masks[:, best : best + 1])
    memory = export(
        Remember(model), (first[2], mask, torch.ones(1)), ["features", "mask", "clicked"], ["memory"], paths["remember"])[0]
    with torch.no_grad():
        second = Encoder(model).eval()(pictures[1])
    memories = torch.from_numpy(memory).expand(MEMORIES, -1, -1).clone()
    repeated = torch.from_numpy(pointers[:, best]).expand(POINTERS, -1).clone()
    masks, scores, _, presence = export(
        Follow(model, position, memory_position), second + (memories, repeated), level + ["memories", "memory_pointers"], seen,
        paths["follow"])
    best = int(np.argmax(scores[0]))
    print(f"the next frame has the ball with an overlap of {overlap(masks[0, best], balls[1]):.3f}, presence {presence[0]:.1f}")

    total = 0
    for path in paths.values():
        data = path.read_bytes()
        total += len(data)
        print(f"{path.name}: Size = {len(data)}  Sha256 = {hashlib.sha256(data).hexdigest()}")
    print(f"in all {total} bytes")


if __name__ == "__main__":
    main()
