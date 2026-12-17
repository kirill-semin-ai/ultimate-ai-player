"""Inspect the exact approved AnimeJaNai assets without opening a GPU session."""

import argparse
from collections import Counter
from dataclasses import dataclass
from hashlib import sha256
import json
from math import prod
from pathlib import Path

import onnx


@dataclass(frozen=True)
class ApprovedModel:
    file: str
    digest: str
    input_shape: tuple[int, ...]
    output_shape: tuple[int, ...]
    study_shape: tuple[int, ...]


MODELS = (
    ApprovedModel("onnx/2xLiveActionV1_SPAN_490000.onnx",
                  "bfa72f3c6347076aed140d0836cee30c27ea434c047beeaf9466469483836ecc",
                  (1, 3, 8, 8), (1, 3, 16, 16), (1, 3, 1080, 1920)),
    ApprovedModel("onnx/2x_AnimeJaNai_HD_V3.1_Balanced_SPANF3_b8f64_unshuffle_fp16.onnx",
                  "b308e93c3dda3c4f9f968295b2b7b8d1c0583a711bca53a08d51134d9d1cbd5c",
                  (1, 3, 8, 8), (1, 3, 16, 16), (1, 3, 1080, 1920)),
    ApprovedModel("onnx/temporalfix_s3_v1_op18_fp16.onnx",
                  "671aa090c89fa048dd3051551fe34f081291a902713831afedafa17fb7dda333",
                  (1, 21, 16, 16), (1, 3, 16, 16), (1, 21, 1080, 1920)),
    ApprovedModel("rife/rife_v4.26.onnx",
                  "3a683f91682a46021f715d7fdf3da46e0a37ee933c176efb0175728aafc977d0",
                  (1, 11, 64, 64), (1, 3, 64, 64), (1, 11, 2176, 3840)),
    ApprovedModel("rife/rife_v4.26_heavy.onnx",
                  "418351da11dbb2ea39309fca0f444356e2a403e3854928d119777f9ac772c72f",
                  (1, 11, 64, 64), (1, 3, 64, 64), (1, 11, 2176, 3840)),
)


def tensor(value):
    kind = value.type.tensor_type
    shape = [dimension.dim_value if dimension.HasField("dim_value") else dimension.dim_param or None
             for dimension in kind.shape.dim]
    return {"name": value.name, "type": onnx.TensorProto.DataType.Name(kind.elem_type), "shape": shape}


def cpu_smoke(approved, graph, model_bytes):
    import numpy as np
    import onnxruntime as ort

    options = ort.SessionOptions()
    options.intra_op_num_threads = 1
    options.inter_op_num_threads = 1
    session = ort.InferenceSession(model_bytes, options, providers=["CPUExecutionProvider"])
    input_value = graph.input[0]
    dtype = np.float16 if input_value.type.tensor_type.elem_type == onnx.TensorProto.FLOAT16 else np.float32
    values = np.arange(np.prod(approved.input_shape), dtype=np.float32).reshape(approved.input_shape)
    tensor_value = (values % 29 / 32).astype(dtype)
    output, = session.run(None, {input_value.name: tensor_value})
    passed = output.shape == approved.output_shape and output.dtype == dtype and bool(np.isfinite(output).all())
    return {"runtime": ort.__version__, "provider": session.get_providers()[0], "inputShape": approved.input_shape,
            "outputShape": output.shape, "outputType": output.dtype.name, "passed": passed}


def estimate_tensor_size(approved, model):
    for dimension, size in zip(model.graph.input[0].type.tensor_type.shape.dim, approved.study_shape):
        dimension.dim_value = size
    for dimension in model.graph.output[0].type.tensor_type.shape.dim:
        dimension.Clear()
    inferred = onnx.shape_inference.infer_shapes(model, data_prop=True).graph
    known = []
    for value in (*inferred.input, *inferred.value_info, *inferred.output):
        info = tensor(value)
        byte_width = {"FLOAT": 4, "FLOAT16": 2}.get(info["type"], 0)
        shape = info["shape"]
        if byte_width and len(shape) == 4 and all(isinstance(size, int) and size > 0 for size in shape):
            known.append({**info, "bytes": prod(shape) * byte_width})
    return {"inputShape": approved.study_shape, "knownFloatTensors": len(known),
            "largestKnownTensor": max(known, key=lambda item: item["bytes"], default=None)}


def inspect(root, approved, verify_cpu):
    result = {"model": approved.file}
    path = root / approved.file
    try:
        with path.open("rb") as stream:
            model_bytes = stream.read(16 * 1024 * 1024 + 1)
    except OSError as error:
        return {**result, "error": type(error).__name__}
    digest = sha256(model_bytes).hexdigest()
    result.update({"bytes": len(model_bytes), "sha256": digest})
    if digest != approved.digest:
        return {**result, "error": "unexpected_model_digest"}

    model = onnx.load_model_from_string(model_bytes)
    graph = model.graph
    operators = Counter(f"{node.domain or 'ai.onnx'}:{node.op_type}" for node in graph.node)
    result.update({
        "opsets": {op.domain or "ai.onnx": op.version for op in model.opset_import},
        "input": [tensor(value) for value in graph.input],
        "output": [tensor(value) for value in graph.output],
        "operators": dict(sorted(operators.items())),
    })
    if verify_cpu:
        try:
            result["cpuSmoke"] = cpu_smoke(approved, graph, model_bytes)
        except (ImportError, RuntimeError, ValueError) as error:
            result["error"] = type(error).__name__
    result["staticEstimate"] = estimate_tensor_size(approved, model)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("animejanai", type=Path, help="animejanai folder in the isolated player copy")
    parser.add_argument("--cpu-smoke", action="store_true", help="run only the CPU provider on small test tensors")
    args = parser.parse_args()
    results = [inspect(args.animejanai, approved, args.cpu_smoke) for approved in MODELS]
    passed = all("error" not in model and (not args.cpu_smoke or model["cpuSmoke"]["passed"]) for model in results)
    print(json.dumps({"passed": passed, "models": results}, indent=2))
    return 0 if passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
