// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using Xunit;

namespace FrameFlow.Tests.Shared;

/// <summary>
/// Shared contract suite for <see cref="IMediaSource"/> implementations (#946).
/// </summary>
public abstract class MediaSourceContractTests
{
    /// <summary>Creates a fresh media source instance for contract checks.</summary>
    protected abstract IMediaSource CreateSource();

    /// <summary>Expected value of <see cref="IMediaSource.IsSeekable"/>.</summary>
    protected abstract bool ExpectedIsSeekable { get; }

    /// <summary>Whether <see cref="IMediaSource.FilePath"/> is expected to be non-null and rooted.</summary>
    protected virtual bool ExpectsFilePath => false;

    /// <summary>Expected value of <see cref="IMediaSource.InputFormat"/>.</summary>
    protected virtual string? ExpectedInputFormat => null;

    [Fact]
    public void DisplayName_IsNonEmpty()
    {
        var source = CreateSource();

        Assert.False(string.IsNullOrWhiteSpace(source.DisplayName));
    }

    [Fact]
    public void IsSeekable_MatchesExpected()
    {
        var source = CreateSource();

        Assert.Equal(ExpectedIsSeekable, source.IsSeekable);
    }

    [Fact]
    public void FilePathAndUri_AreConsistent()
    {
        var source = CreateSource();

        if (ExpectsFilePath)
        {
            Assert.NotNull(source.FilePath);
            Assert.True(Path.IsPathRooted(source.FilePath), $"Expected rooted FilePath, got '{source.FilePath}'.");
            if (source.Uri is not null)
                Assert.True(source.Uri.IsFile, $"Expected file URI when FilePath is set, got '{source.Uri}'.");
        }
        else
        {
            Assert.Null(source.FilePath);
        }
    }

    [Fact]
    public void InputFormat_MatchesExpected()
    {
        var source = CreateSource();

        Assert.Equal(ExpectedInputFormat, source.InputFormat);
    }

    [Fact]
    public void DemuxerOptions_HaveValidUniqueKeysAndValues()
    {
        var source = CreateSource();
        if (source.DemuxerOptions is null)
            return;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source.DemuxerOptions)
        {
            Assert.False(string.IsNullOrWhiteSpace(key), "Demuxer option key must not be null or whitespace.");
            Assert.NotNull(value);
            Assert.True(seen.Add(key), $"Duplicate demuxer option key differing only in case: '{key}'.");
        }
    }

    [Fact]
    public void Properties_AreConsistentAcrossRepeatedReads()
    {
        var source = CreateSource();

        Assert.Equal(source.DisplayName, source.DisplayName);
        Assert.Equal(source.Uri, source.Uri);
        Assert.Equal(source.FilePath, source.FilePath);
        Assert.Equal(source.IsSeekable, source.IsSeekable);
        Assert.Equal(source.InputFormat, source.InputFormat);
        Assert.Equal(source.DemuxerOptions, source.DemuxerOptions);
    }
}
