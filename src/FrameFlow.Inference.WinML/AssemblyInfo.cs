// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.CompilerServices;

// The tests pin the policy mapping and the LUID parsing, which are pure.
[assembly: InternalsVisibleTo("FrameFlow.Inference.WinML.Tests")]
