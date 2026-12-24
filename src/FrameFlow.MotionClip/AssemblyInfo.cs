// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.CompilerServices;

// The clip encoder's frame-writing loop is tested without an encoder.
[assembly: InternalsVisibleTo("FrameFlow.MotionClip.Tests")]
