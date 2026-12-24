#!/usr/bin/env dotnet
#:property TargetFramework=net10.0

// Generates synthetic test media files using FFmpeg for FrameFlow integration tests.
//
// Uses FFmpeg's lavfi filters (testsrc2, sine) to produce a minimal set of media
// files covering key codecs, containers, pixel formats, and edge cases.
// Files are placed in tests/corpus/files/.
// A precise test-expectations manifest is written to tests/corpus/test-expectations.json.
//
// Requires FFmpeg on PATH or in runtimes/{rid}/native/.
//
// Usage:
//   dotnet run scripts/generate-test-corpus.cs
//   dotnet run scripts/generate-test-corpus.cs -- --force
//   dotnet run scripts/generate-test-corpus.cs -- --include-benchmarks
//   dotnet run scripts/generate-test-corpus.cs -- --allow-unavailable
//
// Benchmark fixtures are opt-in: they are large and slow to produce, and no
// conformance test needs them. See Category 6.
//
// A fixture whose encoder this FFmpeg build lacks fails the run, so a corpus
// that is missing files says so. --allow-unavailable reports those fixtures and
// exits 0 when nothing else failed; CI's Debug leg passes it, because the
// pinned LGPL build cannot make them and the tests that need them skip.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

var force = args.Contains("--force", StringComparer.OrdinalIgnoreCase);
var includeBenchmarks = args.Contains("--include-benchmarks", StringComparer.OrdinalIgnoreCase);
var allowUnavailable = args.Contains("--allow-unavailable", StringComparer.OrdinalIgnoreCase);
string? ffmpegOverride = null;
var ffmpegIdx = Array.FindIndex(
    args,
    a => a.Equals("--ffmpeg", StringComparison.OrdinalIgnoreCase)
);
if (ffmpegIdx >= 0 && ffmpegIdx + 1 < args.Length)
    ffmpegOverride = args[ffmpegIdx + 1];

var repoRoot = FindRepoRoot();
var ffmpeg = FindFfmpeg(ffmpegOverride, repoRoot);

if (ffmpeg is null)
{
    Console.Error.WriteLine(
        """
        FFmpeg not found. Either:
          1. Install FFmpeg and ensure it is on PATH
          2. Run: dotnet run scripts/fetch-ffmpeg.cs
          3. Pass --ffmpeg /path/to/ffmpeg
        """
    );
    return 1;
}

var version = RunProcess(ffmpeg, "-version")?.Split('\n').FirstOrDefault() ?? "unknown";
Console.ForegroundColor = ConsoleColor.Cyan;
Console.WriteLine($"Using: {ffmpeg}");
Console.ResetColor();
Console.WriteLine($"       {version}");
Console.WriteLine();

// Which encoders does THIS build have? The pinned runtime is an LGPL build
// (scripts/runtime-manifest.json), configured --disable-libx264
// --disable-libx265 because x264 and x265 are GPL. Fixtures that name a
// missing encoder are reported as unavailable rather than as a generic
// FFmpeg failure, so the reason is legible without reading stderr.
const char NL = (char)10;
var availableEncoders = new HashSet<string>(StringComparer.Ordinal);
foreach (var line in (RunProcess(ffmpeg, "-hide_banner -encoders") ?? "").Split(NL))
{
    var t = line.TrimStart();
    if (t.Length > 7 && (t[0] is 'V' or 'A' or 'S'))
    {
        var name = t.Substring(6).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (name is not null)
            availableEncoders.Add(name);
    }
}

var unavailable = 0;
var missingEncoders = new SortedSet<string>(StringComparer.Ordinal);

var outputDir = Path.Combine(repoRoot, "tests", "corpus", "files");
var subsDir = Path.Combine(repoRoot, "tests", "corpus", "subs");
Directory.CreateDirectory(outputDir);

var generated = 0;
var skipped = 0;
var failed = 0;
var expectations = new List<TestExpectation>();

// ═════════════════════════════════════════════════════════════════════════════
// Category 1: Basic video formats
// ═════════════════════════════════════════════════════════════════════════════

Section("Category 1: Basic video formats");

Gen(
    "test-video-h264-yuv420p.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

Gen(
    "test-video-h265-yuv420p.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libkvazaar -preset fast -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

Gen(
    "test-video-vp9-yuv420p.webm",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libvpx-vp9 -b:v 200k -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

// VP8 has an NVDEC hwaccel in FFmpeg and no D3D11VA or D3D12VA one, so on an NVIDIA GPU it is
// the codec that decodes on CUDA by default (#566).
Gen(
    "test-video-vp8-yuv420p.webm",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libvpx -b:v 200k -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

Gen(
    "test-video-av1-yuv420p.mkv",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libaom-av1 -cpu-used 8 -b:v 200k -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

// ═════════════════════════════════════════════════════════════════════════════
// Category 2: Basic audio formats
// ═════════════════════════════════════════════════════════════════════════════

Section("Category 2: Basic audio formats");

Gen(
    "test-audio-aac.m4a",
    "-f lavfi -i sine=frequency=440:sample_rate=44100:duration=3",
    "-c:a aac -b:a 128k -ac 2",
    new(AudioSampleRate: 44100, AudioChannels: 2, DurationSec: 3.0)
);

Gen(
    "test-audio-mono-aac.m4a",
    "-f lavfi -i sine=frequency=440:sample_rate=44100:duration=3",
    "-c:a aac -b:a 96k -ac 1",
    new(AudioSampleRate: 44100, AudioChannels: 1, DurationSec: 3.0)
);

Gen(
    "test-audio-mp3.mp3",
    "-f lavfi -i sine=frequency=440:sample_rate=44100:duration=3",
    "-c:a libmp3lame -b:a 128k -ac 2",
    new(AudioSampleRate: 44100, AudioChannels: 2, DurationSec: 3.0)
);

Gen(
    "test-audio-opus.ogg",
    "-f lavfi -i sine=frequency=440:sample_rate=48000:duration=3",
    "-c:a libopus -b:a 96k -ac 2",
    new(AudioSampleRate: 48000, AudioChannels: 2, DurationSec: 3.0)
);

Gen(
    "test-audio-flac.flac",
    "-f lavfi -i sine=frequency=440:sample_rate=44100:duration=3",
    "-c:a flac -ac 2",
    new(AudioSampleRate: 44100, AudioChannels: 2, DurationSec: 3.0)
);

// ═════════════════════════════════════════════════════════════════════════════
// Category 3: Combined A/V
// ═════════════════════════════════════════════════════════════════════════════

Section("Category 3: Combined A/V");

Gen(
    "test-av-h264-aac.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=30:duration=3 -f lavfi -i sine=frequency=440:sample_rate=44100:duration=3",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -c:a aac -b:a 128k -ac 2 -shortest",
    new(
        Width: 320,
        Height: 240,
        Fps: 30,
        DurationSec: 3.0,
        AudioSampleRate: 44100,
        AudioChannels: 2
    )
);

Gen(
    "test-av-h264-aac.mkv",
    "-f lavfi -i testsrc2=size=320x240:rate=30:duration=3 -f lavfi -i sine=frequency=440:sample_rate=44100:duration=3",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -c:a aac -b:a 128k -ac 2 -shortest",
    new(
        Width: 320,
        Height: 240,
        Fps: 30,
        DurationSec: 3.0,
        AudioSampleRate: 44100,
        AudioChannels: 2
    )
);

// ═════════════════════════════════════════════════════════════════════════════
// Category 4: Pixel format variety
// ═════════════════════════════════════════════════════════════════════════════

Section("Category 4: Pixel format variety");

Gen(
    "test-video-h264-yuv444p.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libx264 -preset fast -pix_fmt yuv444p -profile:v high444 -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

// Ten bits: a hardware decoder's surfaces hold P010 rather than NV12, and a GPU frame reports its
// pool's format (#430). VP9 profile 2, because libvpx is in the pinned LGPL build and 10-bit
// H.264 and HEVC encoders are not.
Gen(
    "test-video-vp9-yuv420p10.webm",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libvpx-vp9 -b:v 200k -pix_fmt yuv420p10le -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

Gen(
    "test-video-av1-yuv444p-hard.mkv",
    "-f lavfi -i testsrc2=size=1280x720:rate=60:duration=3",
    "-c:v libaom-av1 -cpu-used 8 -b:v 2M -pix_fmt yuv444p -an",
    new(Width: 1280, Height: 720, Fps: 60, DurationSec: 3.0)
);

// Full range, flagged in the stream. VP9 decodes in software as yuv420p carrying the flag, not as
// a JPEG format, so the conversion has to take the range from the frame (#792).
Gen(
    "test-video-vp9-yuv420p-fullrange.webm",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libvpx-vp9 -b:v 200k -pix_fmt yuv420p -color_range pc -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

// Tagged BT.601, which is not the matrix an untagged frame converts with. The transfer off the GPU
// does not carry the tag, so a readback that lost it would convert this clip differently from the
// software decoder (#796). setparams tags the frames, so FFmpeg does not convert them on the way in.
Gen(
    "test-video-vp9-yuv420p-bt601.webm",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3,format=yuv420p,setparams=range=tv:colorspace=bt470bg:color_primaries=bt470bg:color_trc=smpte170m",
    "-c:v libvpx-vp9 -b:v 200k -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

// Tagged BT.709, at 1280x720: eight flat bars whose limited-range samples are the 75% bars in
// BT.709 (white, yellow, cyan, green, magenta, red, blue, black). setparams tags the frames
// themselves: tagged only at the encoder, FFmpeg converts the bars to BT.709 first (#796).
var bt709Bars = "-f lavfi -i nullsrc=size=1280x720:rate=24:duration=0.25,format=yuv420p,geq=lum='if(lt(X*8,W*1),180,if(lt(X*8,W*2),168,if(lt(X*8,W*3),145,if(lt(X*8,W*4),133,if(lt(X*8,W*5),63,if(lt(X*8,W*6),51,if(lt(X*8,W*7),28,16)))))))':cb='if(lt(X*8,W*1),128,if(lt(X*8,W*2),44,if(lt(X*8,W*3),147,if(lt(X*8,W*4),63,if(lt(X*8,W*5),193,if(lt(X*8,W*6),109,if(lt(X*8,W*7),212,128)))))))':cr='if(lt(X*8,W*1),128,if(lt(X*8,W*2),136,if(lt(X*8,W*3),44,if(lt(X*8,W*4),52,if(lt(X*8,W*5),204,if(lt(X*8,W*6),212,if(lt(X*8,W*7),120,128)))))))',setparams=range=tv:colorspace=bt709:color_primaries=bt709:color_trc=bt709";

// FFV1 is lossless, so the decoder returns exactly these samples, and a test can compute what
// each bar converts to.
Gen(
    "test-video-ffv1-bt709-bars.mkv",
    bt709Bars,
    "-c:v ffv1 -an",
    new(Width: 1280, Height: 720, Fps: 24, DurationSec: 0.25)
);

// The same samples tagged BT.601, so a decoder that ignored the tag, and converted as for an
// untagged frame, would fail on one of the two.
Gen(
    "test-video-ffv1-bt601-bars.mkv",
    bt709Bars.Replace("colorspace=bt709:color_primaries=bt709:color_trc=bt709", "colorspace=bt470bg:color_primaries=bt470bg:color_trc=smpte170m"),
    "-c:v ffv1 -an",
    new(Width: 1280, Height: 720, Fps: 24, DurationSec: 0.25)
);

// The same bars in a codec GPUs decode, for the test that the CPU conversion and the presenter's
// shader agree on a BT.709 frame.
Gen(
    "test-video-vp9-bt709-bars.webm",
    bt709Bars,
    "-c:v libvpx-vp9 -b:v 1M -pix_fmt yuv420p -an",
    new(Width: 1280, Height: 720, Fps: 24, DurationSec: 0.25)
);

// The same samples with no colour tag, at an SD and an HD size. An untagged frame converts by its
// height (#841): BT.601 below 720 rows, BT.709 from 720.
var untaggedBars = bt709Bars.Replace("colorspace=bt709:color_primaries=bt709:color_trc=bt709", "colorspace=unknown:color_primaries=unknown:color_trc=unknown");
Gen(
    "test-video-ffv1-untagged-bars-480p.mkv",
    untaggedBars.Replace("size=1280x720", "size=720x480"),
    "-c:v ffv1 -an",
    new(Width: 720, Height: 480, Fps: 24, DurationSec: 0.25)
);
Gen(
    "test-video-ffv1-untagged-bars-1080p.mkv",
    untaggedBars.Replace("size=1280x720", "size=1920x1080"),
    "-c:v ffv1 -an",
    new(Width: 1920, Height: 1080, Fps: 24, DurationSec: 0.25)
);

// Untagged SD bars in a codec GPUs decode, for the test that the presenter's shader follows the
// size rule as the CPU path does.
Gen(
    "test-video-vp9-untagged-bars-480p.webm",
    untaggedBars.Replace("size=1280x720", "size=720x480"),
    "-c:v libvpx-vp9 -b:v 1M -pix_fmt yuv420p -an",
    new(Width: 720, Height: 480, Fps: 24, DurationSec: 0.25)
);

// Four planes, which is one more than the rest of this category has. Every
// other fixture here is one, two or three, and a call site that passed only
// three source plane pointers to sws_scale therefore converted all of them and
// failed every YUVA frame with "bad src image pointers" (#341). ffv1 rather
// than a webp: the demuxer and the codec are not what decides this, the plane
// count is, and ffv1 is builtin so no build can report the fixture UNAVL.
Gen(
    "test-video-ffv1-yuva420p.mkv",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v ffv1 -pix_fmt yuva420p -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

// ═════════════════════════════════════════════════════════════════════════════
// Category 5: Edge cases
// ═════════════════════════════════════════════════════════════════════════════

Section("Category 5: Edge cases");

// The only fixture whose timestamps do not start at zero. MPEG-TS conventionally
// starts at 1.4s, so this needs no flag to produce the offset - remuxing any of
// the others with -output_ts_offset reproduces the same shape, which is how the
// container was ruled out as the variable (#358). Everything above the demuxer
// works in media time, and while every fixture began at zero nothing could reach
// the conversion. -g 24 gives it a keyframe a second so it is also a usable seek
// target, since seek is the other direction of the same conversion.
Gen(
    "test-video-h264-start-offset.ts",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -g 24 -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

// Non-square pixels (#542): 320x240 coded, shown at 128:81. The MP4 muxer writes the stream's
// sample aspect ratio to the container's pasp box, which is what the demuxer reads back.
Gen(
    "test-video-h264-anamorphic.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=1",
    "-vf setsar=32/27 -c:v libopenh264 -preset fast -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 1.0)
);

// The container and the bitstream disagree (#542): the anamorphic fixture's bitstream says 32:27,
// and this stream copy sets the container to 3:2. FFmpeg's av_guess_sample_aspect_ratio takes the
// container's, so a decoder that read only the frame's would show this at the wrong shape.
Gen(
    "test-video-h264-container-aspect.mp4",
    $"-i \"{Path.Combine(outputDir, "test-video-h264-anamorphic.mp4")}\"",
    "-c copy -aspect 2:1",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 1.0)
);

// A display matrix (#542): coded landscape, shown a quarter turn counterclockwise, as ffprobe's
// rotation=90. -noautorotate keeps the encoder from turning the pixels instead, so the matrix
// reaches the output unchanged.
Gen(
    "test-video-h264-rotated.mp4",
    "-display_rotation 90 -noautorotate -f lavfi -i testsrc2=size=320x240:rate=24:duration=1",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 1.0)
);

// B-frames (#784): two between each pair of reference frames, a keyframe every 2 s. The
// preroll from a keyframe to a run's start skips the non-reference frames, and the pinned LGPL
// build has no H.264 encoder that writes them, so this is MPEG-2, whose B-frames are never
// references. test-video-h264-yuv420p.mp4 is the stream without them.
Gen(
    "test-video-mpeg2-bframes.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v mpeg2video -bf 2 -g 48 -q:v 4 -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

// Frames at no single rate (#544): 24 fps for the first second and 8 fps for the next two, in
// frames taken from one 24 fps source, so the intervals are 1/24 s and then 1/8 s. A frame step
// that subtracted an interval from a time, rather than reading the frames', would miss here.
// -fps_mode vfr keeps FFmpeg from filling the gaps with copies. -g 12 puts keyframes in both parts.
Gen(
    "test-video-h264-vfr.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-vf select='lt(n,24)+not(mod(n,3))' -fps_mode vfr -c:v libopenh264 -preset fast -pix_fmt yuv420p -g 12 -an",
    new(Width: 320, Height: 240, DurationSec: 3.0, VideoFrames: 40)
);

// Audio that outlasts the video (#544): one second of picture under three of sound, and so no
// -shortest. A position in the last two seconds is inside the file and past its last frame.
Gen(
    "test-av-audio-tail.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=1 -f lavfi -i sine=frequency=440:sample_rate=44100:duration=3",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -c:a aac -b:a 128k -ac 2",
    new(
        Width: 320,
        Height: 240,
        Fps: 24,
        DurationSec: 3.0,
        AudioSampleRate: 44100,
        AudioChannels: 2,
        VideoFrames: 24
    )
);

// Sparse video under continuous audio (#544): a frame every 5 s for 20 s. The audio between two
// frames, about 230 packets, is more than an audio decoder's packet queue holds, so a run whose
// audio is held back cannot reach the next frame without dropping some.
Gen(
    "test-av-sparse-video.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=1/5:duration=20 -f lavfi -i sine=frequency=440:sample_rate=48000:duration=20",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -c:a aac -b:a 64k -ac 2",
    new(
        Width: 320,
        Height: 240,
        DurationSec: 20.0,
        AudioSampleRate: 48000,
        AudioChannels: 2,
        VideoFrames: 4
    )
);

// Several seconds of sound past a target well inside the file (#544), and a keyframe every 10 s, so the
// walk to that target decodes many frames. The pump fills the audio decoder's queue long before the video
// decoder has reached the frame, which a 3 s file cannot show.
Gen(
    "test-av-long-gop.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=30:duration=12 -f lavfi -i sine=frequency=440:sample_rate=48000:duration=12",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -g 300 -c:a aac -b:a 64k -ac 2",
    new(
        Width: 320,
        Height: 240,
        Fps: 30,
        DurationSec: 12.0,
        AudioSampleRate: 48000,
        AudioChannels: 2,
        VideoFrames: 360
    )
);

// Audio with a cover image (#544). The container lists the picture as a video stream of one
// packet with the attached_pic disposition, and that is all that tells it from a video.
Gen(
    "test-audio-cover.m4a",
    "-f lavfi -i sine=frequency=440:sample_rate=44100:duration=3 -f lavfi -i testsrc2=size=320x240:rate=1:duration=1",
    "-map 0:a -map 1:v -c:a aac -b:a 128k -ac 2 -c:v mjpeg -disposition:v:0 attached_pic",
    new(
        Width: 320,
        Height: 240,
        DurationSec: 3.0,
        AudioSampleRate: 44100,
        AudioChannels: 2,
        VideoFrames: 1
    )
);

Gen(
    "test-subsecond.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=30:duration=0.5 -f lavfi -i sine=frequency=440:sample_rate=44100:duration=0.5",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -c:a aac -b:a 128k -shortest",
    new(
        Width: 320,
        Height: 240,
        Fps: 30,
        DurationSec: 0.5,
        AudioSampleRate: 44100,
        AudioChannels: 2
    )
);

Gen(
    "test-still.png",
    "-f lavfi -i testsrc2=size=320x240:rate=1 -frames:v 1",
    "-c:v png",
    // A still has no timeline of its own. Probed, it opens as png_pipe and reports no
    // duration; opened as image2 with a framerate it reports one frame of 1/framerate.
    // Both are what the demuxer options on IMediaSource are for, so the expectation here
    // is deliberately the probed shape: one frame, no duration.
    new(Width: 320, Height: 240, Fps: 25, DurationSec: 0, VideoFrames: 1)
);

Gen(
    "test-audio-only.mp4",
    "-f lavfi -i sine=frequency=440:sample_rate=44100:duration=3",
    "-c:a aac -b:a 128k -ac 2",
    new(AudioSampleRate: 44100, AudioChannels: 2, DurationSec: 3.0)
);

Gen(
    "test-video-only.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

Gen(
    "test-fps-24.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

Gen(
    "test-fps-30.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=30:duration=3",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 30, DurationSec: 3.0)
);

Gen(
    "test-fps-60.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=60:duration=3",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -an",
    new(Width: 320, Height: 240, Fps: 60, DurationSec: 3.0)
);

Gen(
    "test-1080p-h264-aac.mp4",
    "-f lavfi -i testsrc2=size=1920x1080:rate=30:duration=3 -f lavfi -i sine=frequency=440:sample_rate=44100:duration=3",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -c:a aac -b:a 128k -ac 2 -shortest",
    new(
        Width: 1920,
        Height: 1080,
        Fps: 30,
        DurationSec: 3.0,
        AudioSampleRate: 44100,
        AudioChannels: 2
    )
);

Gen(
    // 1080p60 WITH an audio track. The 1080p entry above is 30fps and the
    // fps-60 entry is 320x240 video-only, so nothing in the corpus previously
    // combined a full-rate HD video load with a live audio clock -- the exact
    // shape that reproduces frame-flow#125. 10s rather than the usual 3s
    // because the symptom is sustained backpressure, which needs time to build.
    "test-1080p60-h264-aac.mp4",
    "-f lavfi -i testsrc2=size=1920x1080:rate=60:duration=10 -f lavfi -i sine=frequency=440:sample_rate=48000:duration=10",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -c:a aac -b:a 128k -ac 2 -shortest",
    new(
        Width: 1920,
        Height: 1080,
        Fps: 60,
        DurationSec: 10.0,
        AudioSampleRate: 48000,
        AudioChannels: 2
    )
);

Gen(
    // Portrait HEVC at a real bitrate: the decode-pressure shape (frame-flow#141).
    //
    // Every other video fixture is 320x240 or 1920x1080 landscape H.264, and the
    // basic set is flat testsrc2 that decodes almost for free. frame-flow#134
    // reproduced on a 720x1280 portrait HEVC clip and did NOT reproduce on
    // 640x360 H.264; the variable separating them was decode cost per unit of
    // wall time, which is what drives the demux queue full and makes the pump
    // shed. Nothing in the corpus could reach that.
    //
    // Three things each carry part of it:
    //
    //   HEVC, via libkvazaar. Not x265 — the pinned runtime disables it as GPL —
    //   but kvazaar is LGPL and produces a real HEVC bitstream, so the decode
    //   path under test is the same one.
    //
    //   The noise filter, for the reason the benchmark category records: flat
    //   testsrc2 encodes to almost nothing and understates any throughput
    //   problem. Without it this fixture would be 720x1280 and still cheap.
    //
    //   12 Mbps, which is where the cost lands without the file becoming
    //   disproportionate. Measured on this box: 6.1 MB for 3 s, against 3.2 MB
    //   at 6 Mbps and 17.4 MB unconstrained. The corpus is 11 MB today, so the
    //   unconstrained version would more than double it to buy decode cost the
    //   constrained one already has.
    //
    // Default tier rather than benchmarks: it encodes in about three seconds
    // here, and a fixture in the opt-in tier is one that most runs do not
    // generate and no test therefore exercises.
    "test-portrait-hevc-pressure.mp4",
    "-f lavfi -i testsrc2=size=720x1280:rate=30:duration=3,noise=alls=14:allf=t:all_seed=12345",
    "-c:v libkvazaar -kvazaar-params bitrate=12000000 -pix_fmt yuv420p -an",
    new(Width: 720, Height: 1280, Fps: 30, DurationSec: 3.0),
    // kvazaar at this size is slower than the 320x240 entries; ~3 s here, but the
    // 60 s default would be tight on a slower box.
    timeoutMs: 180_000
);

Gen(
    "test-multi-audio.mkv",
    "-f lavfi -i sine=frequency=440:sample_rate=44100:duration=3 -f lavfi -i sine=frequency=880:sample_rate=44100:duration=3 -f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libopenh264 -preset fast -pix_fmt yuv420p -c:a aac -b:a 128k -ac 2 -map 2:v -map 0:a -map 1:a -shortest",
    new(
        Width: 320,
        Height: 240,
        Fps: 24,
        DurationSec: 3.0,
        AudioSampleRate: 44100,
        AudioChannels: 2
    )
);

Gen(
    "test-pts-b-frames.mp4",
    "-f lavfi -i testsrc2=size=320x240:rate=24:duration=3",
    "-c:v libx264 -preset fast -pix_fmt yuv420p -bf 2 -b_strategy 0 -an",
    new(Width: 320, Height: 240, Fps: 24, DurationSec: 3.0)
);

var srtPath = Path.Combine(subsDir, "test-subtitles.srt");
if (File.Exists(srtPath))
{
    // -shortest truncates to the SRT end time (~2.5s), yielding ~58 video frames.
    Gen(
        "test-with-subtitles.mkv",
        $"-f lavfi -i testsrc2=size=320x240:rate=24:duration=3 -f lavfi -i sine=frequency=440:sample_rate=44100:duration=3 -f srt -i \"{srtPath}\"",
        "-c:v libopenh264 -preset fast -pix_fmt yuv420p -c:a aac -b:a 128k -ac 2 -c:s srt -map 0:v -map 1:a -map 2:s -shortest",
        new(
            Width: 320,
            Height: 240,
            Fps: 24,
            DurationSec: 2.5,
            AudioSampleRate: 44100,
            AudioChannels: 2
        )
    );
}

// ═════════════════════════════════════════════════════════════════════════════
// ═════════════════════════════════════════════════════════════════════════════
// Category 6: Benchmarks (opt-in, --include-benchmarks)
// ═════════════════════════════════════════════════════════════════════════════
//
// These exist to measure throughput under a realistic decode load, not to check
// conformance. They are skipped by default because they are large and slow: ~84 MB
// and ~50s for the 1080p entry, ~109 MB and ~55s for the 2160p one, against ~1s and
// <1 MB for every other corpus file. Roughly 200 MB and two minutes for the pair.
//
// When skipped they contribute NO test-expectations entry either, so a default
// corpus stays exactly as complete as it was before this category existed.

if (includeBenchmarks)
{
    Section("Category 6: Benchmarks (opt-in)");

    // Why this is not just test-1080p60-h264-aac.mp4 with a longer duration:
    //
    // testsrc2 is a flat synthetic pattern that encodes to almost nothing, so it
    // decodes almost for free and understates any throughput problem. Measured
    // against a real 1080p59.94 H.264 encode on the same box, the plain testsrc2
    // file reported 57.6 fps decoded / 48.2 fps presented where the real file
    // managed 41.8 / 37.3 — it reproduced the shape of frame-flow#145 at roughly
    // 30% of its severity, which is why that issue went unnoticed twice.
    //
    // The `noise` filter is what closes the gap: it forces the encoder to spend
    // real bits, so the decoder does real work. With it, this file measures within
    // a couple of fps of real content on every counter.
    //
    // all_seed fixes the *input*: the noise filter yields the same pixels every
    // run, so the fixture does not drift between regenerations on one machine
    // (verified: two runs, identical hashes). It does NOT make the encoded output
    // byte-identical across machines — the bitstream still depends on the
    // libopenh264 build, and FindFfmpeg deliberately prefers a PATH/Homebrew
    // FFmpeg on macOS over the pinned binary. Treat measurements as comparable
    // within one environment, not across environments.
    //
    // 15 Mbps is deliberate — a 59 Mbps variant measured identically, so this is
    // the realistic end of the range that still reproduces.
    //
    // 45s, not the corpus-standard 3s, because the measurement window is 30s and
    // looping a short file introduces restart bursts that confound the counters.
    Gen(
        "bench-1080p60-h264-aac.mp4",
        "-f lavfi -i testsrc2=size=1920x1080:rate=60:duration=45,noise=alls=14:allf=t:all_seed=12345 -f lavfi -i sine=frequency=440:sample_rate=48000:duration=45",
        "-c:v libopenh264 -rc_mode bitrate -b:v 15M -maxrate 18M -bufsize 30M -pix_fmt yuv420p -c:a aac -b:a 128k -ac 2 -shortest",
        new(
            Width: 1920,
            Height: 1080,
            Fps: 60,
            DurationSec: 45.0,
            AudioSampleRate: 48000,
            AudioChannels: 2
        ),
        // ~50s to encode here; the 60s default would be a coin flip on a slower box.
        timeoutMs: 600_000
    );

    // The 4K sibling, and it measures something the 1080p one cannot reach.
    //
    // At 1080p60 the headless sink keeps up on this box — 1800 of 1800 frames,
    // clean EOS. At 2160p60 it does not, and the reason is not decode: it is that
    // the headless path runs with yieldHardwareFrames false, so every hardware
    // frame is copied GPU->CPU. 4K yuv420p is 12.44 MB a frame, so 60 fps wants
    // ~746 MB/s of readback. The same file through --presenter gpu, which is
    // zero-copy, decodes all 2700 frames and drops four.
    //
    // That gap is the point of the fixture. It is the smallest standard format
    // that puts the readback path over its ceiling, which is where frame-flow#82
    // shows up: on the wallclock clock path the shortfall is not shed and not
    // counted, while the same file with its audio stream sheds and reports it.
    //
    // 20 Mbps, not the 80 Mbps that scaling 1080p's 15 Mbps by pixel count would
    // give. Measured both: 20M decoded 1021 / shed 737, 60M decoded 1053 / shed
    // 684 over the same 30s window. Within run-to-run noise, so this takes the
    // cheaper one — 109 MB against 323 MB, and ~55s to encode against ~81s. Same
    // reasoning as the 1080p entry above, and the same conclusion.
    //
    // Bitrate does not move it because the bottleneck is bytes per *frame*, which
    // is a function of resolution alone. That is also why the noise filter matters
    // less here than at 1080p: it is kept for consistency and for the decode load,
    // not because the readback ceiling needs it.
    //
    // 45s for the same reason as the 1080p entry: the measurement window is 30s
    // and looping a shorter file adds restart bursts that confound the counters.
    Gen(
        "bench-2160p60-h264-aac.mp4",
        "-f lavfi -i testsrc2=size=3840x2160:rate=60:duration=45,noise=alls=14:allf=t:all_seed=12345 -f lavfi -i sine=frequency=440:sample_rate=48000:duration=45",
        "-c:v libopenh264 -rc_mode bitrate -b:v 20M -maxrate 20M -bufsize 40M -pix_fmt yuv420p -c:a aac -b:a 128k -ac 2 -shortest",
        new(
            Width: 3840,
            Height: 2160,
            Fps: 60,
            DurationSec: 45.0,
            AudioSampleRate: 48000,
            AudioChannels: 2
        ),
        // ~55s here. Four times the pixels of the 1080p entry, so a slower box has
        // further to fall — 15 minutes rather than 10.
        timeoutMs: 900_000
    );
}

// Write test-expectations.json
// ═════════════════════════════════════════════════════════════════════════════

var expectationsPath = Path.Combine(repoRoot, "tests", "corpus", "test-expectations.json");
var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
};
File.WriteAllText(expectationsPath, JsonSerializer.Serialize(expectations, jsonOpts));
Console.WriteLine();
Console.ForegroundColor = ConsoleColor.Cyan;
Console.WriteLine($"Wrote test expectations: {expectationsPath}");
Console.ResetColor();

// ═════════════════════════════════════════════════════════════════════════════
// Summary
// ═════════════════════════════════════════════════════════════════════════════

Console.WriteLine();
Console.ForegroundColor = ConsoleColor.Cyan;
Console.WriteLine("=== Summary ===");
Console.ResetColor();
Console.ForegroundColor = ConsoleColor.Green;
Console.WriteLine($"  Generated: {generated}");
Console.ResetColor();
Console.ForegroundColor = ConsoleColor.DarkGray;
Console.WriteLine($"  Skipped:   {skipped}");
Console.ResetColor();
Console.ForegroundColor = failed > 0 ? ConsoleColor.Red : ConsoleColor.DarkGray;
Console.WriteLine($"  Failed:    {failed}");
Console.ResetColor();
Console.ForegroundColor = unavailable > 0 ? ConsoleColor.Yellow : ConsoleColor.DarkGray;
Console.WriteLine($"  Unavail:   {unavailable}");
Console.ResetColor();
Console.WriteLine($"  Output:    {outputDir}");
Console.WriteLine();

if (unavailable > 0)
{
    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine(
        $"{unavailable} fixture(s) need encoders this FFmpeg build does not have: "
            + string.Join(", ", missingEncoders)
    );
    Console.WriteLine(
        """
        The pinned runtime (scripts/runtime-manifest.json) is an LGPL build, so
        it is configured --disable-libx264 --disable-libx265: both are GPL. The
        fixtures above are the ones that cannot be produced any other way —
        4:4:4 chroma and B-frames are beyond what libopenh264 encodes.

        Tests needing them will skip. To generate them, point the script at a
        GPL FFmpeg build:

            dotnet run scripts/generate-test-corpus.cs -- --ffmpeg /path/to/gpl/ffmpeg

        Do not switch the pinned runtime to a GPL build without deciding what
        that means for FrameFlow's own licensing.
        """
    );
    Console.ResetColor();
}

if (failed > 0)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine("Some files failed to generate. This is not an encoder-availability");
    Console.WriteLine("problem — see the FAIL lines above.");
    Console.ResetColor();
}

return failed > 0 || (unavailable > 0 && !allowUnavailable) ? 1 : 0;

// ═════════════════════════════════════════════════════════════════════════════
// Helpers
// ═════════════════════════════════════════════════════════════════════════════

// ffprobe prints one row per matching stream, and a container that declares a
// program - MPEG-TS does - reports the same stream once per program. Comparing the
// whole output against a single expected value then fails with the two sides
// reading identically ("asked for yuv420p, encoder wrote yuv420p"), because the
// difference is an interior newline that Trim cannot reach.
string? FirstLine(string? output) =>
    output
        ?.Split((char)10, StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.Trim())
        .FirstOrDefault(l => l.Length > 0);

void Section(string title)
{
    Console.WriteLine();
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine($"=== {title} ===");
    Console.ResetColor();
}

void Gen(string fileName, string inputs, string options, MediaSpec spec, int timeoutMs = 60_000)
{
    var outPath = Path.Combine(outputDir, fileName);

    // Always record expectations, even if file already exists.
    expectations.Add(
        new TestExpectation(
            Filename: fileName,
            DurationSeconds: spec.DurationSec,
            DurationToleranceMs: spec.DurationToleranceMs,
            Width: spec.Width,
            Height: spec.Height,
            Fps: spec.Fps,
            ExpectedVideoFrames: spec.ExpectedVideoFrames,
            AudioSampleRate: spec.AudioSampleRate,
            AudioChannels: spec.AudioChannels,
            HasVideo: spec.HasVideo,
            HasAudio: spec.HasAudio
        )
    );

    if (!force && File.Exists(outPath))
    {
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine($"  SKIP  {fileName} -- exists");
        Console.ResetColor();
        skipped++;
        return;
    }

    // Named encoders this fixture needs. A build without one cannot produce
    // the file, and substituting a different encoder silently would be worse
    // than not producing it — see the pix_fmt verification below.
    var needed = new List<string>();
    var optTokens = options.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    for (var i = 0; i + 1 < optTokens.Length; i++)
    {
        if (optTokens[i] is "-c:v" or "-c:a" or "-c:s" && !optTokens[i + 1].StartsWith('-'))
            needed.Add(optTokens[i + 1]);
    }

    var absent = needed.Where(e =>
        availableEncoders.Count > 0
        && !availableEncoders.Contains(e)
        && e is not ("copy" or "srt")
    ).ToList();

    if (absent.Count > 0)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"  UNAVL {fileName} -- this build has no {string.Join(", ", absent)}");
        Console.ResetColor();
        foreach (var e in absent)
            missingEncoders.Add(e);
        unavailable++;
        return;
    }

    Console.WriteLine($"  GEN   {fileName}");

    var arguments = $"-y -loglevel warning {inputs} {options} \"{outPath}\"";

    try
    {
        var psi = new ProcessStartInfo(ffmpeg!, arguments)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi)!;

        // Drain stderr on a separate task. Reading it to completion first would
        // block until FFmpeg exits, which makes the WaitForExit timeout below
        // unreachable — a stalled encoder would hang the generator forever.
        var stderrTask = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }

            // A half-written file passes the File.Exists check on the next run and
            // would then be treated as a valid fixture.
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { /* best effort */ }

            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"  FAIL  {fileName} (timed out after {timeoutMs / 1000}s; partial output removed)");
            Console.ResetColor();
            failed++;
            return;
        }

        var stderr = stderrTask.GetAwaiter().GetResult();

        if (proc.ExitCode != 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"  FAIL  {fileName} (exit code {proc.ExitCode})");
            if (!string.IsNullOrWhiteSpace(stderr))
                Console.WriteLine($"        {stderr.Trim()}");
            Console.ResetColor();
            failed++;
            return;
        }

        // Verify the encoder honoured the request. FFmpeg exits 0 when an
        // encoder silently downconverts — libopenh264 accepts "-pix_fmt
        // yuv444p" and writes yuv420p, and accepts "-bf 2" and writes no
        // B-frames. A fixture that exists but encodes something other than
        // what it is named for is worse than a missing one: it passes the
        // presence check and tests the wrong thing.
        var wantPixFmt = Array.IndexOf(optTokens, "-pix_fmt") is var pfi && pfi >= 0 && pfi + 1 < optTokens.Length
            ? optTokens[pfi + 1]
            : null;
        if (wantPixFmt is not null)
        {
            var probe = FindFfprobe(ffmpeg!);
            // Only the first field: a stream with side data, such as a display matrix, appends
            // it to the row after a comma.
            var actual = probe is null
                ? null
                : FirstLine(RunProcess(
                    probe,
                    $"-v error -select_streams v:0 -show_entries stream=pix_fmt -of csv=p=0 \"{outPath}\""
                ))?.Split(',')[0];

            // An unverifiable output is treated as a failed one. Accepting it
            // would defeat the whole point of the check: the fixture would ship
            // with whatever the encoder decided to write, which is the silent
            // substitution this guard exists to catch.
            if (string.IsNullOrEmpty(actual))
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine(
                    $"  FAIL  {fileName} -- asked for {wantPixFmt}, could not verify "
                        + (probe is null ? "(ffprobe not found)" : "(ffprobe returned nothing)")
                );
                Console.ResetColor();
                File.Delete(outPath);
                failed++;
                return;
            }

            if (actual != wantPixFmt)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine(
                    $"  FAIL  {fileName} -- asked for {wantPixFmt}, encoder wrote {actual}"
                );
                Console.ResetColor();
                File.Delete(outPath);
                failed++;
                return;
            }
        }

        // Same check for B-frames, and for the same reason: libopenh264 accepts
        // "-bf 2" and writes none, exiting 0. A fixture named for frame
        // reordering that contains no B pictures tests the opposite of what it
        // claims.
        var bfIdx = Array.IndexOf(optTokens, "-bf");
        if (bfIdx >= 0 && bfIdx + 1 < optTokens.Length && int.TryParse(optTokens[bfIdx + 1], out var wantBf) && wantBf > 0)
        {
            var probe = FindFfprobe(ffmpeg!);
            var hasB = probe is null
                ? null
                : FirstLine(RunProcess(
                    probe,
                    $"-v error -select_streams v:0 -show_entries stream=has_b_frames -of csv=p=0 \"{outPath}\""
                ));

            if (string.IsNullOrEmpty(hasB) || hasB == "0")
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine(
                    $"  FAIL  {fileName} -- asked for {wantBf} B-frames, file reports has_b_frames="
                        + (string.IsNullOrEmpty(hasB) ? "(unverifiable)" : hasB)
                );
                Console.ResetColor();
                File.Delete(outPath);
                failed++;
                return;
            }
        }

        var sizeKb = new FileInfo(outPath).Length / 1024.0;
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine(
            $"        OK {sizeKb:F1} KB  (expect {spec.ExpectedVideoFrames?.ToString() ?? "-"} video frames)"
        );
        Console.ResetColor();
        generated++;
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"  FAIL  {fileName} -- {ex.Message}");
        Console.ResetColor();
        failed++;
    }
}

/// <summary>
/// ffprobe sits beside ffmpeg in every layout this script supports (PATH,
/// runtimes/{rid}/native/, or an explicit --ffmpeg path). Returns null when it
/// is absent, in which case output verification is skipped rather than fatal.
/// </summary>
static string? FindFfprobe(string ffmpegPath)
{
    var dir = Path.GetDirectoryName(ffmpegPath);
    if (string.IsNullOrEmpty(dir))
        return null;
    var name = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ffprobe.exe" : "ffprobe";
    var candidate = Path.Combine(dir, name);
    return File.Exists(candidate) ? candidate : null;
}

static string? FindFfmpeg(string? overridePath, string repoRoot)
{
    if (overridePath is not null && File.Exists(overridePath))
        return overridePath;

    var exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
    var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";

    // On macOS the bundled ffmpeg binary is extracted from a Homebrew bottle and
    // keeps @@HOMEBREW_CELLAR@@ placeholder paths that are never resolved outside
    // of a real Homebrew install. It also requires libavdevice/libavfilter/libpostproc
    // which are not bundled. Prefer the system ffmpeg (Homebrew keg or PATH) so the
    // binary actually resolves its own dylib dependencies at runtime.
    if (OperatingSystem.IsMacOS())
    {
        var homebrewPrefix = arch == "arm64" ? "/opt/homebrew" : "/usr/local";

        // Prefer the keg-only ffmpeg binary for version consistency.
        var kegBin = Path.Combine(homebrewPrefix, "opt", "ffmpeg", "bin", "ffmpeg");
        if (File.Exists(kegBin))
            return kegBin;

        // Fall back to whatever is on PATH (e.g. a brew-linked or system ffmpeg).
        var pathDirs = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? [];
        foreach (var dir in pathDirs)
        {
            var candidate = Path.Combine(dir, "ffmpeg");
            if (File.Exists(candidate))
                return candidate;
        }

        // Last resort: bundled binary (may fail if it was extracted from a raw bottle).
        var bundled = Path.Combine(repoRoot, "runtimes", $"osx-{arch}", "native", "ffmpeg");
        if (File.Exists(bundled))
            return bundled;

        return null;
    }

    // Windows / Linux: bundled binary works reliably; fall back to PATH.
    var rid = OperatingSystem.IsWindows() ? $"win-{arch}" : $"linux-{arch}";
    var bundledPath = Path.Combine(repoRoot, "runtimes", rid, "native", $"ffmpeg{exeExt}");
    if (File.Exists(bundledPath))
        return bundledPath;

    var systemPathDirs =
        Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? [];
    foreach (var dir in systemPathDirs)
    {
        var candidate = Path.Combine(dir, $"ffmpeg{exeExt}");
        if (File.Exists(candidate))
            return candidate;
    }

    return null;
}

static string? RunProcess(string exe, string arguments)
{
    try
    {
        var psi = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi)!;
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(5_000);
        return output.Trim();
    }
    catch
    {
        return null;
    }
}

static string FindRepoRoot()
{
    var dir = Environment.CurrentDirectory;
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir, "FrameFlow.slnx")))
            return dir;
        dir = Path.GetDirectoryName(dir);
    }
    return Environment.CurrentDirectory;
}

// ═════════════════════════════════════════════════════════════════════════════
// Types (must be after all top-level statements and local functions)
// ═════════════════════════════════════════════════════════════════════════════

record MediaSpec(
    int? Width = null,
    int? Height = null,
    int? Fps = null,
    double DurationSec = 0,
    int? AudioSampleRate = null,
    int? AudioChannels = null,
    int? VideoFrames = null
)
{
    public bool HasVideo => Width is not null;
    public bool HasAudio => AudioSampleRate is not null;

    /// <summary>
    /// Frame count, derived from rate x duration unless <c>VideoFrames</c> states it. A
    /// still image is the case that needs stating: it has one frame and no duration, so the
    /// product is zero and the derivation is wrong rather than merely unknown.
    /// </summary>
    public int? ExpectedVideoFrames =>
        VideoFrames ?? (HasVideo ? (int)(Fps!.Value * DurationSec) : null);

    /// <summary>
    /// Lossy audio codecs (AAC, MP3, Opus) add encoder delay/padding of up to ~300ms.
    /// FLAC is lossless but the resampler may add a few ms. Allow generous tolerance.
    /// </summary>
    public int DurationToleranceMs => DurationSec < 1 ? 500 : 350;
}

record TestExpectation(
    string Filename,
    double DurationSeconds,
    int DurationToleranceMs,
    int? Width,
    int? Height,
    int? Fps,
    int? ExpectedVideoFrames,
    int? AudioSampleRate,
    int? AudioChannels,
    bool HasVideo,
    bool HasAudio
);
