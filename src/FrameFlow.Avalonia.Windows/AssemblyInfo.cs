// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("FrameFlow.Avalonia.Windows.Tests")]

// The view's setup and logger tests run in FrameFlow.Avalonia.Tests, which has a headless Avalonia app.
[assembly: InternalsVisibleTo("FrameFlow.Avalonia.Tests")]
