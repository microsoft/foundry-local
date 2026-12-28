# Bring your own model

Register an existing model directory in the local catalog, run native chat, then
unregister it without deleting its assets.

Supply an already exported, compatible ONNX Runtime GenAI chat model directory
containing `genai_config.json`, weights, and tokenizer files. Provider selection
comes from that config; the sample does not convert, copy, or download model assets.

After the SDK setup in the [Python samples README](../README.md):

```bash
python -m pip install -r requirements.txt
python src/app.py /path/to/model-directory
```

The sample registers `sample-byom:1` with task `chat-completion` in the local
catalog, rather than rescanning the public model cache.

### Florence-2 vision tasks

With a Florence-capable ONNX Runtime GenAI build, register a Florence-2 export
with task `vision-language-chat`. Use the package exported for your provider
(CPU FP32, CUDA FP16, or WebGPU FP32). Keep both ONNX graphs and their external
weights, image-processing config, and tokenizer files together.

Send one user message containing one image and one task prompt such as
`<CAPTION>`, `<OD>`, or `<OCR_WITH_REGION>`. Use the existing chat session API,
or send a Chat Completions request to `/catalogs/local/v1/chat/completions` for a
locally registered model. Each request is independent; do not send conversation
history, system instructions, tools, or sampling options. Detection and region
OCR return text with `<loc_N>` markers. Use the original image dimensions to
convert those markers to pixel coordinates. Prompt usage counts the encoder's
text and image tokens; the completion limit counts generated content tokens.
See the [GenAI Florence sample](https://github.com/microsoft/onnxruntime-genai/blob/main/examples/python/florence2.py)
for task tags and region parsing.
