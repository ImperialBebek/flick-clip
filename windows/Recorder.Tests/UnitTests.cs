using Xunit;

namespace Flick.Tests;

public class VideoRingTests
{
    [Fact]
    public void ResizeRetainsFramesAndStillCutsOnKeyframes()
    {
        var ring = Ring(5, 50);
        ring.Resize(8, long.MaxValue);
        Assert.Equal(5, ring.Seconds);
        ring.Resize(2, long.MaxValue);
        var saved = ring.Snapshot()!;
        Assert.Equal(20, saved.Frames.Length);
        Assert.True(saved.Frames[0].Key);
        ring.Add(new Fragment(50_000_000L, true, new byte[100]), 550_000_000);
        Assert.Equal(2100, ring.Bytes);
    }

    // 10 fps, a keyframe every second.
    private static VideoRing Ring(int seconds, int frames, long maxBytes = long.MaxValue)
    {
        var ring = new VideoRing(seconds, 10, maxBytes);
        ring.SetInit([1]);
        for (var i = 0; i < frames; i++)
            ring.Add(new Fragment(i * 1_000_000L, i % 10 == 0, new byte[100]), 500_000_000 + i * 1_000_000L);
        return ring;
    }

    [Fact]
    public void KeepsTheShortestKeyframeAlignedWindow()
    {
        var ring = Ring(3, 100);
        var snapshot = ring.Snapshot()!;
        Assert.True(snapshot.Frames[0].Key);
        Assert.Equal(70_000_000, snapshot.Frames[0].Pts);
        Assert.Equal(3 * Clock.PerSecond, snapshot.Duration);
        Assert.Equal(3, ring.Seconds, 3);
        Assert.Equal(3000, ring.Bytes);
    }

    [Fact]
    public void ShorterSaveStartsAtTheKeyframeBeforeTheCut()
    {
        var snapshot = Ring(10, 100).Snapshot(2)!;
        Assert.Equal(80_000_000, snapshot.Frames[0].Pts);
        snapshot = Ring(10, 95).Snapshot(2)!;
        Assert.Equal(70_000_000, snapshot.Frames[0].Pts);
    }

    [Fact]
    public void ByteLimitDropsWholeGops()
    {
        var ring = Ring(60, 100, maxBytes: 2500);
        Assert.InRange(ring.Bytes, 1, 2500);
        Assert.True(ring.Snapshot()!.Frames[0].Key);
    }

    [Fact]
    public void NothingIsKeptBeforeTheFirstKeyframe()
    {
        var ring = new VideoRing(5, 10);
        ring.SetInit([1]);
        ring.Add(new Fragment(0, false, new byte[1]), 0);
        Assert.Null(ring.Snapshot());
        Assert.Equal(0, ring.Seconds);
    }

    [Fact]
    public void EpochComesFromTheBestArrival()
    {
        var ring = new VideoRing(5, 10);
        ring.SetInit([1]);
        ring.Add(new Fragment(0, true, new byte[1]), 10_900_000);       // late
        ring.Add(new Fragment(1_000_000, false, new byte[1]), 11_200_000); // on time
        Assert.Equal(10_200_000 - 200_000, ring.Snapshot()!.Epoch);
    }
}

public class PcmTimelineTests
{
    [Fact]
    public void UnwrittenTimeIsSilenceAndCostsNothing()
    {
        var track = new PcmTimeline("t");
        track.Write(10, new short[200]);
        Assert.Equal(0, track.Bytes);
        Assert.All(track.Read(0, 48_000), s => Assert.Equal(0, s));
    }

    [Fact]
    public void WritesAcrossSecondsAndMixesWithClipping()
    {
        var track = new PcmTimeline("t");
        track.Write(47_999, new short[] { 30_000, -30_000, 100, 200 });
        track.Write(47_999, new short[] { 30_000, -30_000 });
        Assert.Equal(new short[] { 0, 0, short.MaxValue, short.MinValue, 100, 200, 0, 0 }, track.Read(47_998, 4));
        track.TrimBefore(48_000);
        Assert.Equal(new short[] { 0, 0, 100, 200 }, track.Read(47_999, 2));
    }

    [Fact]
    public void PacketJitterStaysContiguousButRealGapsAreKept()
    {
        var placer = new PacketPlacer();
        Assert.Equal(48_000, placer.Place(Clock.PerSecond, 480));
        Assert.Equal(48_480, placer.Place(Clock.PerSecond + 105_000, 480)); // 0.5 ms late
        Assert.Equal(96_000, placer.Place(2 * Clock.PerSecond, 480));        // silence in between
    }
}

public class NamingAndRoutingTests
{
    private static readonly DateTime Time = new(2026, 12, 26, 13, 5, 9);

    [Fact]
    public void NamesFollowTheTemplate()
    {
        Assert.Equal("R_E_P_O__2026-12-26_130509", ClipNames.Render("{game}_{date}_{time}", "R.E.P.O.", Time));
        Assert.Equal("clip_2026-12-26_130509", ClipNames.Render("{game}_{date}_{time}", null, Time));
        Assert.Equal("a_b_Doom", ClipNames.Render("a/b {game}".Replace(' ', '_'), "Doom", Time));
        Assert.Equal("Doom_2026-12-26_130509", ClipNames.Render("{nope}", "Doom", Time));
        Assert.False(ClipNames.ValidTemplate("{date}"));
        Assert.False(ClipNames.ValidTemplate("{game}{game}"));
        Assert.False(ClipNames.ValidTemplate("{game}_{"));
    }

    [Fact]
    public void PublishingNeverReplacesAClip()
    {
        var folder = Directory.CreateTempSubdirectory("flick-names-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "x.mp4"), "old");
            var temp = Path.Combine(folder, "t.part");
            File.WriteAllText(temp, "new");
            Assert.Equal(Path.Combine(folder, "x-2.mp4"), ClipNames.Publish(temp, folder, "x"));
            Assert.Equal("old", File.ReadAllText(Path.Combine(folder, "x.mp4")));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void AppsAreClassifiedAndGroupedByProcessFamily()
    {
        Assert.Equal(AppCategory.Game, AudioMixer.Classify(5, "eldenring", true, 1));
        Assert.Equal(AppCategory.Voice, AudioMixer.Classify(5, "Discord", false, 1));
        Assert.Equal(AppCategory.Other, AudioMixer.Classify(5, "chrome", false, 1));
        Assert.Null(AudioMixer.Classify(1, "chrome", false, 1));
        var processes = new Dictionary<uint, ProcessEntry>
        {
            [10] = new(1, "explorer"), [20] = new(10, "chrome"), [21] = new(20, "chrome"), [22] = new(21, "chrome"),
        };
        Assert.Equal(20u, AudioMixer.Root(22, processes));
        Assert.Contains(10u, AudioMixer.Ancestors(22, processes));
        Assert.DoesNotContain(22u, AudioMixer.Ancestors(10, processes));
    }

    [Fact]
    public void LauncherCannotDuplicateGameOrSuppressAnIndependentSibling()
    {
        var processes = new Dictionary<uint, ProcessEntry>
        {
            [1] = new(0, "launcher"), [2] = new(1, "browser"), [3] = new(1, "game"),
            [4] = new(3, "renderer"), [5] = new(2, "helper")
        };
        var wanted = new Dictionary<uint, AppCategory>
        {
            [2] = AppCategory.Other, [1] = AppCategory.Other, [3] = AppCategory.Game,
            [4] = AppCategory.Game, [5] = AppCategory.Other
        };
        AudioMixer.SelectRoots(wanted, processes);
        Assert.Equal(new uint[] { 2, 3 }, wanted.Keys.Order());
    }

    [Fact]
    public void GameFoldersAndValveFilesAreRead()
    {
        Assert.Equal("Elden Ring", Games.FolderName(@"D:\S\steamapps\common\Elden Ring\Game\eldenring.exe", @"\steamapps\common\"));
        Assert.Null(Games.FolderName(@"C:\Windows\notepad.exe", @"\steamapps\common\"));
        var fields = Games.ValveFields("\"AppState\"\n{\n\t\"name\"\t\t\"R.E.P.O.\"\n\t\"installdir\"\t\t\"REPO\"\n}");
        Assert.Equal("R.E.P.O.", fields["name"]);
        Assert.Equal("REPO", fields["installdir"]);
    }

    [Fact]
    public void EpicGamesAreFoundByTheirInstallMarkerAndTheLauncherIsNot()
    {
        var root = Directory.CreateTempSubdirectory("flick-epic-").FullName;
        try
        {
            var bin = Path.Combine(root, "Epic Games", "Fortnite", "FortniteGame", "Binaries", "Win64");
            Directory.CreateDirectory(bin);
            Directory.CreateDirectory(Path.Combine(root, "Epic Games", "Fortnite", ".egstore"));
            var games = new Games();
            Assert.Equal("Fortnite", games.NameOf(Path.Combine(bin, "FortniteClient-Win64-Shipping.exe")));
            foreach (var helper in new[] { "FortniteLauncher", "FortniteBootstrapper", "FortniteClient-Win64-Shipping_EAC_EOS" })
                Assert.Null(games.NameOf(Path.Combine(bin, helper + ".exe")));
            Assert.Null(games.NameOf(Path.Combine(root, "Epic Games", "Launcher", "EpicGamesLauncher.exe")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ThisMachinesFortniteInstallIsRecognisedIfPresent()
    {
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            @"Epic Games\Fortnite\FortniteGame\Binaries\Win64\FortniteClient-Win64-Shipping.exe");
        if (File.Exists(exe)) Assert.Equal("Fortnite", new Games().NameOf(exe));
    }

    [Fact]
    public void EncoderOrderPrefersAv1AndAlwaysFallsBackToH264()
    {
        var auto = VideoCapture.Candidates(new RecorderSettings()).Select(e => e.Name).ToList();
        Assert.Equal("av1_amf", auto[0]);
        Assert.Contains("h264_amf", auto);
        Assert.Equal("libx264", auto[^1]);
        var forced = VideoCapture.Candidates(new RecorderSettings { Encoder = "h264_nvenc", Codec = "h264" });
        Assert.All(forced, e => Assert.Equal("h264_nvenc", e.Name));
        Assert.Throws<ArgumentException>(() => VideoCapture.Candidates(new RecorderSettings { Codec = "vp9" }));
    }

    [Fact]
    public void CaptureUsesGpuFramesOnEveryHardwarePath()
    {
        var primary = string.Join(' ', VideoCapture.Arguments(new RecorderSettings(), new Encoder("av1_amf"), 1, monitor: 1234));
        Assert.Contains("gfxcapture=hmonitor=1234:max_framerate=60", primary);
        Assert.DoesNotContain("hwdownload", primary);
        var args = string.Join(' ', VideoCapture.Arguments(new RecorderSettings(), new Encoder("av1_amf"), 1));
        Assert.Contains("ddagrab=output_idx=1:framerate=60", args);
        Assert.Contains("vpp_amf=w=-2:h='min(ih,1080)':format=nv12", args);
        Assert.DoesNotContain("hwdownload", args);
        Assert.Contains("-b:v 7200k", args);
    }
}
