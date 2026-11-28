# Voice models of «Кто говорит»

`voice-segmentation.onnx` — pyannote segmentation 3.0 (https://huggingface.co/pyannote/segmentation-3.0),
converted to ONNX and quantized (int8) by the sherpa-onnx project
(https://github.com/k2-fsa/sherpa-onnx/releases/tag/speaker-segmentation-models). MIT License, Copyright (c) 2022 CNRS.
SHA-256 d582f4b4c6b48205de7e0643c57df0df5615a3c176189be3fc461e9d18827b5d.

The voice print model is not stored here: the app downloads it on first use (ReplioDesktop/Services/VoiceModels.cs).
It is 3D-Speaker CAM++ (`3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx`, Apache-2.0,
https://github.com/modelscope/3D-Speaker) from the sherpa-onnx `speaker-recongition-models` release.
