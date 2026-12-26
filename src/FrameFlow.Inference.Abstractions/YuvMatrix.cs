// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Inference;

/// <summary>The matrix a stage that reads YUV frames converts their samples to RGB with.</summary>
public enum YuvMatrix
{
    /// <summary>
    /// ITU-R BT.601. Leave <see cref="ImageToTensorOptions.YuvMatrix"/> unset (<see langword="null"/>)
    /// to use the frame's signalled matrix and the height size rule instead (#388).
    /// </summary>
    Bt601,

    /// <summary>ITU-R BT.709, which most HD sources are encoded with.</summary>
    Bt709,

    /// <summary>ITU-R BT.2020 non-constant luminance.</summary>
    Bt2020,
}
