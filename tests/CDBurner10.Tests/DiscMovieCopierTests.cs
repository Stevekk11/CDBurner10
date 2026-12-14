using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;

namespace CDBurner10.Tests;

public sealed class DiscMovieCopierTests : IDisposable
{
    private readonly string _rootDir;

    public DiscMovieCopierTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"CDBurner10_MoviesTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootDir);
    }

    [Fact]
    public void ScanDirectory_FindsMoviesInNestedSubfoldersAndMatchesSubtitles()
    {
        var discDir = Path.Combine(_rootDir, "disc");
        var subA = Path.Combine(discDir, "Kids", "Cartoons");
        var subB = Path.Combine(discDir, "Extras");
        Directory.CreateDirectory(subA);
        Directory.CreateDirectory(subB);

        File.WriteAllBytes(Path.Combine(discDir, "root_movie.MP4"), new byte[1024]);
        File.WriteAllBytes(Path.Combine(subA, "shrek.avi"), new byte[2048]);
        File.WriteAllText(Path.Combine(subA, "shrek.srt"), "1\n00:00:01,000 --> 00:00:02,000\nHi");
        File.WriteAllText(Path.Combine(subA, "shrek.cs.srt"), "1\n00:00:01,000 --> 00:00:02,000\nAhoj");
        File.WriteAllBytes(Path.Combine(subB, "trailer.mkv"), new byte[512]);
        File.WriteAllText(Path.Combine(subB, "readme.txt"), "not a movie");
        File.WriteAllBytes(Path.Combine(subB, "cover.jpg"), new byte[128]);

        var found = DiscMovieCopier.ScanDirectory(discDir);

        Assert.Equal(3, found.Count);
        Assert.Contains(found, m => m.FileName == "root_movie.MP4" && m.Subfolder == string.Empty && m.SizeBytes == 1024);
        Assert.Contains(found, m => m.FileName == "trailer.mkv" && m.Subfolder == "Extras" && m.SizeBytes == 512);

        var shrek = Assert.Single(found, m => m.FileName == "shrek.avi");
        Assert.Equal(Path.Combine("Kids", "Cartoons"), shrek.Subfolder);
        Assert.Equal(2, shrek.SidecarSubtitles.Count);
    }

    [Fact]
    public async Task CopyMoviesAsync_FlatModeDisambiguatesCollisionsAndCopiesSubtitles()
    {
        var discDir = Path.Combine(_rootDir, "disc2");
        var folder1 = Path.Combine(discDir, "A");
        var folder2 = Path.Combine(discDir, "B");
        var destDir = Path.Combine(_rootDir, "dest_flat");
        Directory.CreateDirectory(folder1);
        Directory.CreateDirectory(folder2);

        File.WriteAllBytes(Path.Combine(folder1, "clip.avi"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(folder1, "clip.srt"), "sub1");
        File.WriteAllBytes(Path.Combine(folder2, "clip.avi"), [5, 6, 7, 8]);
        File.WriteAllText(Path.Combine(folder2, "clip.srt"), "sub2");

        var items = DiscMovieCopier.ScanDirectory(discDir);
        var result = await DiscMovieCopier.CopyMoviesAsync(
            items,
            destDir,
            preserveSubfolders: false,
            includeSubtitles: true,
            overwriteExisting: false);

        Assert.Equal(2, result.FilesCopied);
        Assert.Equal(2, result.SubtitlesCopied);
        Assert.Empty(result.FailedFiles);
        Assert.True(File.Exists(Path.Combine(destDir, "clip.avi")));
        Assert.True(File.Exists(Path.Combine(destDir, "clip.srt")));
        Assert.True(File.Exists(Path.Combine(destDir, "clip (2).avi")));
        Assert.True(File.Exists(Path.Combine(destDir, "clip (2).srt")));
    }

    [Fact]
    public async Task CopyMoviesAsync_PreserveSubfoldersRecreatesTree()
    {
        var discDir = Path.Combine(_rootDir, "disc3");
        var nested = Path.Combine(discDir, "Holiday", "2024");
        var destDir = Path.Combine(_rootDir, "dest_tree");
        Directory.CreateDirectory(nested);

        File.WriteAllBytes(Path.Combine(nested, "beach.mp4"), [10, 20, 30]);

        var items = DiscMovieCopier.ScanDirectory(discDir);
        var result = await DiscMovieCopier.CopyMoviesAsync(
            items,
            destDir,
            preserveSubfolders: true,
            includeSubtitles: false);

        Assert.Equal(1, result.FilesCopied);
        Assert.True(File.Exists(Path.Combine(destDir, "Holiday", "2024", "beach.mp4")));
    }

    [Fact]
    public void IsLegacyFormat_DistinguishesNativeMp4FromLegacyVideo()
    {
        Assert.False(DiscMovieCopier.IsLegacyFormat("movie.mp4"));
        Assert.False(DiscMovieCopier.IsLegacyFormat("movie.M4V"));
        Assert.False(DiscMovieCopier.IsLegacyFormat("readme.txt"));
        Assert.False(DiscMovieCopier.IsLegacyFormat("photo.jpg"));
        Assert.True(DiscMovieCopier.IsLegacyFormat("old.avi"));
        Assert.True(DiscMovieCopier.IsLegacyFormat("clip.WMV"));
        Assert.True(DiscMovieCopier.IsLegacyFormat("dvd.vob"));
        Assert.True(DiscMovieCopier.IsLegacyFormat("rip.mkv"));
    }

    [Fact]
    public void ScanDirectory_SupportsMoviesOnlyPicturesOnlyAndBothFilters()
    {
        var discDir = Path.Combine(_rootDir, "disc_media_filter");
        var photosDir = Path.Combine(discDir, "DCIM", "100CANON");
        var videosDir = Path.Combine(discDir, "Videos");
        Directory.CreateDirectory(photosDir);
        Directory.CreateDirectory(videosDir);

        File.WriteAllBytes(Path.Combine(photosDir, "IMG_0001.JPG"), new byte[256]);
        File.WriteAllBytes(Path.Combine(photosDir, "IMG_0002.png"), new byte[512]);
        File.WriteAllBytes(Path.Combine(photosDir, "IMG_0003.HEIC"), new byte[1024]);
        File.WriteAllBytes(Path.Combine(videosDir, "holiday.mp4"), new byte[2048]);
        File.WriteAllText(Path.Combine(videosDir, "holiday.srt"), "sub");
        File.WriteAllText(Path.Combine(discDir, "notes.txt"), "ignore");

        var moviesOnly = DiscMovieCopier.ScanDirectory(discDir, filter: DiscMediaFilter.MoviesOnly);
        var picturesOnly = DiscMovieCopier.ScanDirectory(discDir, filter: DiscMediaFilter.PicturesOnly);
        var both = DiscMovieCopier.ScanDirectory(discDir, filter: DiscMediaFilter.MoviesAndPictures);

        Assert.Single(moviesOnly);
        Assert.Equal(DiscMediaKind.Movie, moviesOnly[0].Kind);

        Assert.Equal(3, picturesOnly.Count);
        Assert.All(picturesOnly, p => Assert.Equal(DiscMediaKind.Picture, p.Kind));
        Assert.All(picturesOnly, p => Assert.Empty(p.SidecarSubtitles));

        Assert.Equal(4, both.Count);
        Assert.Equal(1, both.Count(x => x.Kind == DiscMediaKind.Movie));
        Assert.Equal(3, both.Count(x => x.Kind == DiscMediaKind.Picture));
    }

    [Fact]
    public async Task CopyMoviesAsync_CopiesPicturesAndPreservesSubfolders()
    {
        var discDir = Path.Combine(_rootDir, "disc_pics_copy");
        var album = Path.Combine(discDir, "Trip", "Day1");
        var destDir = Path.Combine(_rootDir, "dest_pics");
        Directory.CreateDirectory(album);

        File.WriteAllBytes(Path.Combine(album, "sunset.jpg"), [0xFF, 0xD8, 0xFF, 0xE0]);
        File.WriteAllBytes(Path.Combine(album, "clip.mp4"), [1, 2, 3, 4, 5]);

        var items = DiscMovieCopier.ScanDirectory(discDir, filter: DiscMediaFilter.MoviesAndPictures);
        var result = await DiscMovieCopier.CopyMoviesAsync(
            items,
            destDir,
            preserveSubfolders: true,
            includeSubtitles: true);

        Assert.Equal(2, result.FilesCopied);
        Assert.Empty(result.FailedFiles);
        Assert.True(File.Exists(Path.Combine(destDir, "Trip", "Day1", "sunset.jpg")));
        Assert.True(File.Exists(Path.Combine(destDir, "Trip", "Day1", "clip.mp4")));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_rootDir)) Directory.Delete(_rootDir, recursive: true); } catch { }
    }
}
