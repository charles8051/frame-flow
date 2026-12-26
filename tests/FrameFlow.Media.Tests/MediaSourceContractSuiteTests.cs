// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Tests.Shared;

namespace FrameFlow.Media.Tests;

public sealed class FileMediaSourceContractTests : MediaSourceContractTests
{
    protected override IMediaSource CreateSource() =>
        MediaSource.FromFile(Path.Combine(Path.GetTempPath(), "sample.mp4"));

    protected override bool ExpectedIsSeekable => true;

    protected override bool ExpectsFilePath => true;
}

public sealed class FileUriMediaSourceContractTests : MediaSourceContractTests
{
    protected override IMediaSource CreateSource() =>
        MediaSource.FromUri(new Uri(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sample.mp4"))));

    protected override bool ExpectedIsSeekable => true;

    protected override bool ExpectsFilePath => true;
}

public sealed class HttpUriMediaSourceContractTests : MediaSourceContractTests
{
    protected override IMediaSource CreateSource() =>
        MediaSource.FromUri(new Uri("https://example.com/stream.m3u8"));

    protected override bool ExpectedIsSeekable => false;

    protected override bool ExpectsFilePath => false;
}

public sealed class StillMediaSourceContractTests : MediaSourceContractTests
{
    protected override IMediaSource CreateSource() =>
        MediaSource.FromStill(Path.Combine(Path.GetTempPath(), "frame.png"), TimeSpan.FromSeconds(2));

    protected override bool ExpectedIsSeekable => true;

    protected override bool ExpectsFilePath => true;

    protected override string? ExpectedInputFormat => "image2";
}
