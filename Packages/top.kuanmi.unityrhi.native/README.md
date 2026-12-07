# UnityRHI native runtime

The Windows x64 native bridge is from [UnityRHI v1.0.3](https://github.com/Kuan-Mi/UnityDLSSNR/releases/tag/v1.0.3). The managed package is pinned to the same release commit in the project manifest.

The NVIDIA-signed frame-generation runtime is version 310.9.16 from [NVIDIA Streamline SDK 2.14.16](https://github.com/NVIDIA-RTX/Streamline/releases/tag/v2.14.16). It is packaged alongside UnityRHI so the native NGX loader can find it. The NVIDIA-signed 310.9.16 super-resolution runtime is also included alongside UnityRHI for the Windows Editor. The Windows build callback updates the separate HDRP runtime beside the player executable.

SHA-256 for nvngx_dlssg.dll is 8D59D49B36410DD6B62FEF2503A5871D347415BD85D943FA0848563A95DD50C7.

The bundled UnityRHI binary applies [dlss-multiframe.patch](NativeSource~/dlss-multiframe.patch) to the pinned source. The patch adds the driver-negotiated 2×–6× interface and paces each generated image through the DXGI proxy. To rebuild the corresponding source, apply it from the root of UnityRHI v1.0.3, then build the UnityRHINative Release target with MSVC and the Windows SDK.
