"""Writes the tiny detector used by --object-detector-checks. It needs onnx and numpy.

Each 8 px cell of a 64 px RGB input becomes one 8 px box. A red cell is "ball" and a blue cell is "rim".
The result can be checked by hand, so the test covers preprocessing, layout and coordinates.
"""
from pathlib import Path
import numpy as np
import onnx
from onnx import TensorProto as T, helper as h, numpy_helper as n

SIZE, CELL = 64, 8


def build(half: bool):
    kind = np.float16 if half else np.float32
    side = SIZE // CELL
    y, x = np.mgrid[0:side, 0:side].reshape(2, -1)
    boxes = np.stack([(x + .5) * CELL, (y + .5) * CELL, np.full(x.shape, CELL), np.full(x.shape, CELL)])[None].astype(np.float32)
    weights = np.array([[1, -1, -1], [-1, -1, 1]], kind).reshape(2, 3, 1, 1)
    nodes = [h.make_node("Cast", ["images"], ["typed"], to=T.FLOAT16 if half else T.FLOAT),
             h.make_node("AveragePool", ["typed"], ["cells"], kernel_shape=[CELL, CELL], strides=[CELL, CELL]),
             h.make_node("Conv", ["cells", "weights"], ["mixed"]),
             h.make_node("Relu", ["mixed"], ["positive"]),
             h.make_node("Reshape", ["positive", "shape"], ["flat"]),
             h.make_node("Cast", ["flat"], ["scores"], to=T.FLOAT),
             h.make_node("Concat", ["boxes", "scores"], ["predictions"], axis=1)]
    graph = h.make_graph(nodes, "object-grid",
                         [h.make_tensor_value_info("images", T.FLOAT, [1, 3, SIZE, SIZE])],
                         [h.make_tensor_value_info("predictions", T.FLOAT, [1, 6, side * side])],
                         [n.from_array(weights, "weights"), n.from_array(boxes, "boxes"),
                          n.from_array(np.array([1, 2, side * side], np.int64), "shape")])
    model = h.make_model(graph, opset_imports=[h.make_opsetid("", 17)], ir_version=9, producer_name="AccessRelay test fixture")
    onnx.checker.check_model(model, full_check=True)
    return model


for name, half in (("object-grid-fp32.bin", False), ("object-grid-fp16.bin", True)):
    Path(__file__).with_name(name).write_bytes(build(half).SerializeToString())
