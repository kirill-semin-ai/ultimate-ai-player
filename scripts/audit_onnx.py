"""Локальная статическая проверка ONNX. Требует Python 3.10+ и пакет onnx."""
import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import sys

import onnx

LIMIT = 256 * 1024 * 1024
STANDARD_DOMAINS = {"", "ai.onnx", "ai.onnx.ml"}


def walk_messages(root):
    """Обходит также функции, обучающие графы, sparse initializers и подграфы."""
    pending = [root]
    while pending:
        current = pending.pop()
        yield current
        for field, value in current.ListFields():
            if field.message_type is None:
                continue
            if field.is_repeated:
                pending.extend(value)
            else:
                pending.append(value)


def signature(values):
    result = []
    for value in values:
        if not value.type.HasField("tensor_type"):
            result.append({"type": "non-tensor"})
            continue
        tensor = value.type.tensor_type
        shape = None
        if tensor.HasField("shape"):
            shape = [d.dim_value if d.HasField("dim_value") else "*" for d in tensor.shape.dim]
        result.append({"type": onnx.TensorProto.DataType.Name(tensor.elem_type), "shape": shape})
    return result


def inspect(model_bytes):
    # Разбор строки protobuf не загружает внешние тензоры по путям из модели.
    model = onnx.load_model_from_string(model_bytes)
    ops = Counter()
    unknown_domains = set()
    external = 0
    for msg in walk_messages(model):
        if isinstance(msg, onnx.TensorProto):
            if msg.data_location == onnx.TensorProto.EXTERNAL or len(msg.external_data):
                external += 1
        elif isinstance(msg, onnx.NodeProto):
            domain = msg.domain or "ai.onnx"
            ops[(domain, msg.op_type)] += 1
            if domain not in STANDARD_DOMAINS:
                unknown_domains.add(domain)
        elif isinstance(msg, (onnx.OperatorSetIdProto, onnx.FunctionProto)):
            if msg.domain not in STANDARD_DOMAINS:
                unknown_domains.add(msg.domain)

    checker = "skipped-external-data" if external else "passed"
    if not external:
        try:
            # ONNX checker локально сверяет схемы. Движок вывода не запускается.
            onnx.checker.check_model(model, full_check=False)
        except (ValueError, RuntimeError, onnx.checker.ValidationError):
            checker = "failed"
    return {
        "bytes": len(model_bytes),
        "sha256": hashlib.sha256(model_bytes).hexdigest(),
        "onnx_version": onnx.__version__,
        "ir": model.ir_version,
        "opsets": {i.domain or "ai.onnx": i.version for i in model.opset_import},
        "inputs": signature(model.graph.input),
        "outputs": signature(model.graph.output),
        "operators": {f"{domain}::{op}": n for (domain, op), n in sorted(ops.items())},
        "external_tensors": external,
        "nonstandard_domains": sorted(unknown_domains),
        "local_functions": len(model.functions),
        "checker": checker,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("model", type=Path)
    args = parser.parse_args()
    try:
        with args.model.open("rb") as stream:
            data = stream.read(LIMIT + 1)
        if len(data) > LIMIT:
            parser.exit(2, "Размер превышает предел проверки 256 МиБ.\n")
        result = inspect(data)
    except Exception as exc:
        # Не выводить пути, имена узлов или текст произвольного исключения в отчёт.
        print(f"Не удалось прочитать или разобрать модель ({type(exc).__name__}).", file=sys.stderr)
        return 2
    print(json.dumps(result, ensure_ascii=True, indent=2))
    return 0 if result["checker"] == "passed" and not result["nonstandard_domains"] and not result["local_functions"] else 2


if __name__ == "__main__":
    sys.exit(main())
