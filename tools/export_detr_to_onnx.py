import argparse
from pathlib import Path

import torch
from transformers import AutoModelForObjectDetection


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Exporta um modelo DETR do Hugging Face para ONNX."
    )
    parser.add_argument("model_id", help="ID do repositório, por exemplo Dricz/gun-obj-detection")
    parser.add_argument("--output", default="model.onnx", help="Arquivo ONNX de saída")
    parser.add_argument("--size", type=int, default=800, help="Largura e altura da entrada")
    args = parser.parse_args()

    model = AutoModelForObjectDetection.from_pretrained(args.model_id)
    model.eval()
    sample = torch.zeros((1, 3, args.size, args.size), dtype=torch.float32)
    output_path = Path(args.output)
    output_path.parent.mkdir(parents=True, exist_ok=True)

    torch.onnx.export(
        model,
        (sample,),
        str(output_path),
        input_names=["pixel_values"],
        output_names=["logits", "pred_boxes"],
        dynamic_axes={
            "pixel_values": {0: "batch"},
            "logits": {0: "batch"},
            "pred_boxes": {0: "batch"},
        },
        opset_version=17,
        dynamo=False,
    )
    print(f"Modelo exportado para {output_path}")


if __name__ == "__main__":
    main()
