using System.Diagnostics;
using System.Runtime.InteropServices;
using CDBurner10.Core.Audio;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Ripping;
using CDBurner10.Core.Dvd;
using CDBurner10.Core.Iso;
using CDBurner10.Core.Native;
using CDBurner10.Core.Telemetry;
using CDBurner10.Core.Utilities;

namespace CDBurner10.Cli;

internal static class Commands
{
    public static void ListDrives(HashSet<string> flags)
    {
        bool writeOnly = flags.Contains("-writeonly");
        var drives = BurningEngine.Drives;
        foreach (var drive in drives)
        {
            if (!writeOnly || drive.IsWriter)
            {
                Console.WriteLine("{0:0}: {1} {2} ({3}:\\)", drive.Index, drive.Vendor, drive.Product, drive.Letter);
            }
        }
    }

    private static DriveModel? GetValidDrive(short deviceIndex)
    {
        var drive = BurningEngine.GetDrive(deviceIndex);
        if (drive is null)
        {
            Console.WriteLine("Drive index '{0}' is invalid.", deviceIndex);
            return null;
        }
        return drive;
    }

    public static void Eject(short deviceIndex)
    {
        var drive = GetValidDrive(deviceIndex);
        if (drive is null) return;
        Console.WriteLine("Ejecting disc...");
        drive.Eject();
    }

    public static void Load(short deviceIndex)
    {
        var drive = GetValidDrive(deviceIndex);
        if (drive is null) return;
        Console.WriteLine("Closing tray...");
        drive.Load();
    }

    public static void WaitForDisc(short deviceIndex)
    {
        var drive = GetValidDrive(deviceIndex);
        if (drive is null) return;
        while (drive.State != 0)
        {
            Thread.Sleep(500);
            drive.GetDiscInfo(refresh: true);
        }
    }

    public static void Erase(short deviceIndex)
    {
        var drive = GetValidDrive(deviceIndex);
        if (drive is null) return;

        var disc = drive.GetDiscInfo(refresh: true);
        if (!disc.HasDisc)
        {
            Console.WriteLine("No disc loaded in drive.");
            return;
        }
        if (!disc.IsErasable)
        {
            Console.WriteLine("Disc is not erasable.");
            return;
        }

        Console.WriteLine("Erasing disc, please wait...");
        using var _ = SystemPowerHelper.PreventSleep("Erasing disc");
        var service = new DiscEraserService();
        var progress = new Progress<EraseProgress>(p => Console.WriteLine("{0}%", p.Percent));
        var mediaCategory = TelemetryMappers.MapMediaCategory(disc.DiscType);
        var mediaType = TelemetryMappers.MapMediaType(disc.DiscType);
        var driveManufacturer = TelemetryMappers.MapDriveManufacturer(drive.Vendor, drive.Product);
        var sw = Stopwatch.StartNew();
        try
        {
            service.EraseAsync(drive, fullErase: false, ejectAfterErase: false, progress).GetAwaiter().GetResult();
            Program.TrackOperation(TelemetryOperation.EraseDisc, TelemetryOutcome.Succeeded, mediaCategory, durationSeconds: (int)sw.Elapsed.TotalSeconds, mediaType: mediaType, driveManufacturer: driveManufacturer);
            Console.WriteLine("Finished erasing the disc.");
        }
        catch (OperationCanceledException)
        {
            Program.TrackOperation(TelemetryOperation.EraseDisc, TelemetryOutcome.Cancelled, mediaCategory, durationSeconds: (int)sw.Elapsed.TotalSeconds, errorCategory: TelemetryErrorCategory.Cancelled, mediaType: mediaType, driveManufacturer: driveManufacturer);
            throw;
        }
        catch (Exception ex)
        {
            Program.TrackOperation(TelemetryOperation.EraseDisc, TelemetryOutcome.Failed, mediaCategory, durationSeconds: (int)sw.Elapsed.TotalSeconds, errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex), mediaType: mediaType, driveManufacturer: driveManufacturer);
            throw;
        }
    }

    public static void BurnIso(short deviceIndex, CommandLineOptions options)
    {
        var drive = GetValidDrive(deviceIndex);
        if (drive is null) return;

        if (!options.HasAtLeastOneFile())
        {
            Console.WriteLine("No ISO image file specified.");
            return;
        }

        string sourcePath = options.GetFirstFile().SourcePath;
        Console.WriteLine("Starting to burn ISO image from {0}...", sourcePath);

        var burner = new ImageBurner();
        var burnOptions = new ImageBurnOptions
        {
            Drive = drive,
            ImageFileName = sourcePath,
            WriteSpeedKBps = ResolveSpeedKBps(drive, options),
            FinalizeDisc = options.Flags.Contains("-close"),
            EjectAfterBurn = options.Flags.Contains("-eject")
        };

        var progress = new Progress<BurnProgress>(p =>
        {
            if (p.Phase == BurnPhase.Burning) Console.WriteLine("{0}%", p.Percent);
        });

        using var _ = SystemPowerHelper.PreventSleep("Burning ISO image");
        var discType = drive.GetDiscInfo(refresh: false).DiscType;
        var mediaCategory = TelemetryMappers.MapMediaCategory(discType);
        var mediaType = TelemetryMappers.MapMediaType(discType);
        var driveManufacturer = TelemetryMappers.MapDriveManufacturer(drive.Vendor, drive.Product);
        var sw = Stopwatch.StartNew();
        try
        {
            burner.BurnAsync(burnOptions, progress).GetAwaiter().GetResult();
            Program.TrackOperation(TelemetryOperation.BurnIso, TelemetryOutcome.Succeeded, mediaCategory, durationSeconds: (int)sw.Elapsed.TotalSeconds, mediaType: mediaType, driveManufacturer: driveManufacturer);
        }
        catch (OperationCanceledException)
        {
            Program.TrackOperation(TelemetryOperation.BurnIso, TelemetryOutcome.Cancelled, mediaCategory, durationSeconds: (int)sw.Elapsed.TotalSeconds, errorCategory: TelemetryErrorCategory.Cancelled, mediaType: mediaType, driveManufacturer: driveManufacturer);
            throw;
        }
        catch (Exception ex)
        {
            Program.TrackOperation(TelemetryOperation.BurnIso, TelemetryOutcome.Failed, mediaCategory, durationSeconds: (int)sw.Elapsed.TotalSeconds, errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex), mediaType: mediaType, driveManufacturer: driveManufacturer);
            throw;
        }
    }

    public static void BurnData(short deviceIndex, CommandLineOptions options)
    {
        bool saveIsoOnly = options.Arguments.ContainsKey("-iso");
        DriveModel? drive = null;
        if (!saveIsoOnly)
        {
            drive = GetValidDrive(deviceIndex);
            if (drive is null) return;
        }

        var burner = new GenericDataBurner
        {
            FileDateTimeMode = options.Flags.Contains("-changefiledates")
                ? FileDateMode.Current
                : FileDateMode.Original,
            UseUtcFileDates = true
        };

        if (options.Arguments.TryGetValue("-udf", out var udfArg))
        {
            burner.SetFileSystemType(DataFileSystem.Udf);
            burner.UdfVersion = udfArg switch
            {
                "2.6" => UdfVersion.V2_60,
                "2.5" => UdfVersion.V2_50,
                "2.01" => UdfVersion.V2_01,
                "2.0" => UdfVersion.V2_00,
                "1.5" => UdfVersion.V1_50,
                _ => UdfVersion.V1_02
            };
        }

        if (options.Arguments.TryGetValue("-format", out var formatArg) &&
            formatArg.Equals("iso", StringComparison.OrdinalIgnoreCase))
        {
            burner.SetFileSystemType(DataFileSystem.IsoJoliet);
        }

        if (options.Arguments.TryGetValue("-layout", out var layoutPath))
        {
            var compilation = new DataCompilation(burner);
            Console.WriteLine("Loading compilation...");
            try
            {
                compilation.Load(layoutPath);
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.Message);
                return;
            }
        }
        else
        {
            if (drive is not null && options.Flags.Contains("-import"))
            {
                try
                {
                    burner.ImportTrack(drive, -1);
                    Console.WriteLine("Existing layout imported successfully.");
                }
                catch (COMException ex)
                {
                    Console.WriteLine("Could not import existing layout ({0}).", ex.Message);
                }
            }

            foreach (var item in options.FilesAndFolders)
            {
                if (item.IsFile)
                {
                    try
                    {
                        using (File.OpenRead(item.SourcePath)) { }
                        burner.AddFile(item.SourcePath, string.IsNullOrWhiteSpace(item.TargetPath) ? "\\" : item.TargetPath);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Warning: Skipping {0} because file cannot be accessed ({1}).", item.SourcePath, ex.Message);
                    }
                }
                else if (item.IsDir)
                {
                    var errors = burner.AddDirectory(item.SourcePath, string.IsNullOrWhiteSpace(item.TargetPath) ? "\\" : item.TargetPath);
                    foreach (var err in errors)
                    {
                        Console.WriteLine("Warning: Skipping {0} ({1}).", err.FilePath, err.Message);
                    }
                }
            }
        }

        string volumeName = options.Arguments.TryGetValue("-name", out var nameArg) ? nameArg : string.Empty;

        var progress = new Progress<BurnProgress>(p =>
        {
            if (p.Phase == BurnPhase.Burning) Console.WriteLine("{0}%", p.Percent);
            else if (p.Phase == BurnPhase.Verifying) Console.WriteLine("Verifying: {0}%", p.Percent);
        });

        if (saveIsoOnly)
        {
            string isoPath = options.Arguments["-iso"].Trim();
            Console.WriteLine("Creating ISO image at {0}, {1} Files, Size: {2}",
                isoPath, burner.FileCount, FileSizeFormatter.Format(burner.TotalSizeBytes));
            using var _ = SystemPowerHelper.PreventSleep("Creating ISO image");
            var isoFs = TelemetryMappers.MapFileSystem(burner.FileSystemType);
            var isoSw = Stopwatch.StartNew();
            try
            {
                burner.SaveIsoAsync(isoPath, volumeName, progress).GetAwaiter().GetResult();
                Program.TrackOperation(TelemetryOperation.SaveDataIso, TelemetryOutcome.Succeeded, TelemetryMediaCategory.ImageFile, isoFs, durationSeconds: (int)isoSw.Elapsed.TotalSeconds);
                return;
            }
            catch (OperationCanceledException)
            {
                Program.TrackOperation(TelemetryOperation.SaveDataIso, TelemetryOutcome.Cancelled, TelemetryMediaCategory.ImageFile, isoFs, durationSeconds: (int)isoSw.Elapsed.TotalSeconds, errorCategory: TelemetryErrorCategory.Cancelled);
                throw;
            }
            catch (Exception ex)
            {
                Program.TrackOperation(TelemetryOperation.SaveDataIso, TelemetryOutcome.Failed, TelemetryMediaCategory.ImageFile, isoFs, durationSeconds: (int)isoSw.Elapsed.TotalSeconds, errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex));
                throw;
            }
        }

        var mode = WriteMode.Auto;
        if (options.Flags.Contains("-dao")) mode = WriteMode.DAO96;
        else if (options.Flags.Contains("-sao")) mode = WriteMode.SAO;
        else if (options.Flags.Contains("-tao")) mode = WriteMode.TAO;

        var burnOptions = new DataBurnOptions
        {
            Drive = drive!,
            WriteSpeedKBps = ResolveSpeedKBps(drive!, options),
            Mode = mode,
            FinalizeDisc = options.Flags.Contains("-close"),
            VerifyData = options.Flags.Contains("-verify"),
            EjectAfterBurn = options.Flags.Contains("-eject"),
            VolumeName = volumeName
        };

        Console.WriteLine("Starting to write disc...{0} Files, Size: {1}",
            burner.FileCount, FileSizeFormatter.Format(burner.TotalSizeBytes));
        using var __ = SystemPowerHelper.PreventSleep("Burning data disc");
        var fs = TelemetryMappers.MapFileSystem(burner.FileSystemType);
        var discType = drive!.GetDiscInfo(refresh: false).DiscType;
        var mediaCategory = TelemetryMappers.MapMediaCategory(discType);
        var mediaType = TelemetryMappers.MapMediaType(discType);
        var driveManufacturer = TelemetryMappers.MapDriveManufacturer(drive.Vendor, drive.Product);
        var sw = Stopwatch.StartNew();
        try
        {
            burner.BurnAsync(burnOptions, progress).GetAwaiter().GetResult();
            Program.TrackOperation(TelemetryOperation.BurnData, TelemetryOutcome.Succeeded, mediaCategory, fs, durationSeconds: (int)sw.Elapsed.TotalSeconds, isVerifyEnabled: burnOptions.VerifyData, mediaType: mediaType, driveManufacturer: driveManufacturer);
            Console.WriteLine("Burning data disc completed.");
        }
        catch (OperationCanceledException)
        {
            Program.TrackOperation(TelemetryOperation.BurnData, TelemetryOutcome.Cancelled, mediaCategory, fs, durationSeconds: (int)sw.Elapsed.TotalSeconds, isVerifyEnabled: burnOptions.VerifyData, errorCategory: TelemetryErrorCategory.Cancelled, mediaType: mediaType, driveManufacturer: driveManufacturer);
            throw;
        }
        catch (Exception ex)
        {
            Program.TrackOperation(TelemetryOperation.BurnData, TelemetryOutcome.Failed, mediaCategory, fs, durationSeconds: (int)sw.Elapsed.TotalSeconds, isVerifyEnabled: burnOptions.VerifyData, errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex), mediaType: mediaType, driveManufacturer: driveManufacturer);
            throw;
        }
    }

    public static int BurnAudio(short deviceIndex, CommandLineOptions options)
    {
        var drive = GetValidDrive(deviceIndex);
        if (drive is null) return -1;

        BassAudioEngine.Initialize();
        var compilation = new AudioCompilation();

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = true
        };

        foreach (var item in options.FilesAndFolders)
        {
            if (item.IsFile)
            {
                if (Path.GetExtension(item.SourcePath).Equals(".axp", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var errors = compilation.Load(item.SourcePath);
                        Console.WriteLine("Loaded compilation: {0} ({1} track(s))", item.SourcePath, compilation.Tracks.Count);
                        foreach (var err in errors)
                            Console.WriteLine("Warning: Skipping {0} ({1}).", err.FilePath, err.Message);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Error loading compilation '{0}': {1}", item.SourcePath, ex.Message);
                    }
                }
                else if (PlaylistParser.IsSupportedPlaylist(item.SourcePath))
                {
                    var errors = compilation.ImportPlaylist(item.SourcePath);
                    Console.WriteLine("Imported playlist: {0}", item.SourcePath);
                    foreach (var err in errors)
                        Console.WriteLine("Warning: Skipping {0} ({1}).", err.FilePath, err.Message);
                }
                else
                {
                    AddAudioFile(compilation, item.SourcePath);
                }
            }
            else if (item.IsDir)
            {
                var files = Directory.GetFiles(item.SourcePath, "*", enumOpts);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                {
                    AddAudioFile(compilation, file);
                }
            }
        }

        if (compilation.Tracks.Count == 0)
        {
            Console.WriteLine("No tracks to burn.");
            return -1;
        }

        int pauseSeconds = 2;
        if (options.Arguments.TryGetValue("-pause", out var pauseArg) &&
            int.TryParse(pauseArg.Trim(), out int parsedPause))
        {
            pauseSeconds = Math.Clamp(parsedPause, 0, 10);
        }

        double crossfadeSeconds = 0;
        if (options.Arguments.TryGetValue("-crossfade", out var cfArg) &&
            double.TryParse(cfArg.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedCf) &&
            double.IsFinite(parsedCf) && parsedCf > 0)
        {
            crossfadeSeconds = Math.Clamp(parsedCf, 0.5, 15.0);
        }

        var replayGain = CDBurner10.Core.Settings.ReplayGainMode.None;
        if (options.Arguments.TryGetValue("-replaygain", out var rgArg))
        {
            replayGain = rgArg.Trim().ToLowerInvariant() switch
            {
                "track" => CDBurner10.Core.Settings.ReplayGainMode.Track,
                "album" => CDBurner10.Core.Settings.ReplayGainMode.Album,
                _ => CDBurner10.Core.Settings.ReplayGainMode.None
            };
        }

        var gapMode = crossfadeSeconds > 0
            ? AudioGapMode.Crossfade
            : options.Flags.Contains("-dao")
                ? AudioGapMode.DaoGapless
                : AudioGapMode.TaoPause;

        bool finalizeDisc = options.Flags.Contains("-close");
        bool explicitCdText = options.Flags.Contains("-cdtext");
        bool noCdText = options.Flags.Contains("-nocdtext");
        bool enableCdText = !noCdText && (explicitCdText || finalizeDisc);

        if (gapMode != AudioGapMode.TaoPause && !finalizeDisc)
        {
            Console.WriteLine("Warning: Disc-at-Once (DAO) mode always finalizes the disc.");
            finalizeDisc = true;
        }
        else if (explicitCdText && !noCdText && !finalizeDisc)
        {
            Console.WriteLine("Warning: CD-Text requires Disc-at-Once (DAO) with disc finalization; enabling finalization.");
            finalizeDisc = true;
        }

        var burnOptions = new AudioBurnOptions
        {
            Drive = drive,
            WriteSpeedKBps = ResolveSpeedKBps(drive, options),
            GapMode = gapMode,
            PauseSeconds = pauseSeconds,
            CrossfadeSeconds = crossfadeSeconds,
            EnableCdText = enableCdText,
            ReplayGainMode = replayGain,
            FinalizeDisc = finalizeDisc,
            TestBurn = options.Flags.Contains("-simulate"),
            EjectAfterBurn = options.Flags.Contains("-eject")
        };

        Console.WriteLine("Starting to write disc...{0} tracks", compilation.Tracks.Count);
        using var _ = SystemPowerHelper.PreventSleep("Burning audio CD");
        var burner = new CDBurner10.Core.Burning.AudioBurner();
        var progress = new Progress<BurnProgress>(p =>
        {
            if (p.Phase == BurnPhase.Burning) Console.WriteLine("{0}%", p.Percent);
        });
        var mediaType = TelemetryMappers.MapMediaType(drive.GetDiscInfo(refresh: false).DiscType);
        var driveManufacturer = TelemetryMappers.MapDriveManufacturer(drive.Vendor, drive.Product);
        TelemetryAudioMode GetEffectiveMode() =>
            burner.EffectiveAudioMode != TelemetryAudioMode.None
                ? burner.EffectiveAudioMode
                : TelemetryMappers.MapAudioMode(burnOptions.GapMode);
        var sw = Stopwatch.StartNew();
        try
        {
            burner.BurnAsync(compilation, burnOptions, progress).GetAwaiter().GetResult();
            Program.TrackOperation(TelemetryOperation.BurnAudio, TelemetryOutcome.Succeeded, TelemetryMediaCategory.Cd, TelemetryFileSystem.AudioCd, durationSeconds: (int)sw.Elapsed.TotalSeconds, mediaType: mediaType, driveManufacturer: driveManufacturer, audioMode: GetEffectiveMode(), failureStage: TelemetryFailureStage.None);
            Console.WriteLine("Audio disc burned successfully.");
            return 0;
        }
        catch (OperationCanceledException)
        {
            Program.TrackOperation(TelemetryOperation.BurnAudio, TelemetryOutcome.Cancelled, TelemetryMediaCategory.Cd, TelemetryFileSystem.AudioCd, durationSeconds: (int)sw.Elapsed.TotalSeconds, errorCategory: TelemetryErrorCategory.Cancelled, mediaType: mediaType, driveManufacturer: driveManufacturer, audioMode: GetEffectiveMode(), failureStage: burner.LastFailureStage);
            throw;
        }
        catch (Exception ex)
        {
            Program.TrackOperation(TelemetryOperation.BurnAudio, TelemetryOutcome.Failed, TelemetryMediaCategory.Cd, TelemetryFileSystem.AudioCd, durationSeconds: (int)sw.Elapsed.TotalSeconds, errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex), mediaType: mediaType, driveManufacturer: driveManufacturer, audioMode: GetEffectiveMode(), failureStage: burner.LastFailureStage);
            throw;
        }
    }

    private static void AddAudioFile(AudioCompilation compilation, string file)
    {
        try
        {
            if (BassAudioEngine.IsAudioFile(file))
            {
                compilation.Tracks.Add(AudioTrackItem.FromFile(file));
                Console.WriteLine("Added: " + file);
            }
            else
            {
                Console.WriteLine("Skipped: " + file);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.Message);
        }
    }

    public static void BurnVideo(short deviceIndex, CommandLineOptions options)
    {
        bool saveIsoOnly = options.Arguments.ContainsKey("-iso");
        DriveModel? drive = null;
        if (!saveIsoOnly)
        {
            drive = GetValidDrive(deviceIndex);
            if (drive is null) return;
        }

        string videoDir = options.FilesAndFolders.FirstOrDefault(f => f.IsDir).SourcePath ?? string.Empty;
        string volumeName = options.Arguments.TryGetValue("-name", out var nameArg) ? nameArg : string.Empty;

        var burnOptions = new DvdVideoBurnOptions
        {
            Drive = drive,
            VideoTsDirectory = videoDir,
            VolumeName = volumeName,
            Padding = true,
            WriteSpeedKBps = drive is not null ? ResolveSpeedKBps(drive, options) : 0,
            EjectAfterBurn = options.Flags.Contains("-eject")
        };

        var burner = new DvdVideoBurner();
        var progress = new Progress<BurnProgress>(p =>
        {
            if (p.Phase == BurnPhase.Burning) Console.WriteLine("{0}%", p.Percent);
        });

        if (saveIsoOnly)
        {
            string isoPath = options.Arguments["-iso"].Trim();
            Console.WriteLine("Creating ISO image at {0}, using folder \"{1}\"", isoPath, videoDir);
            using var _ = SystemPowerHelper.PreventSleep("Creating Video DVD ISO");
            var isoSw = Stopwatch.StartNew();
            try
            {
                burner.SaveIsoAsync(burnOptions, isoPath, progress).GetAwaiter().GetResult();
                Program.TrackOperation(TelemetryOperation.BurnVideoDvd, TelemetryOutcome.Succeeded, TelemetryMediaCategory.ImageFile, TelemetryFileSystem.VideoDvd, durationSeconds: (int)isoSw.Elapsed.TotalSeconds);
                return;
            }
            catch (OperationCanceledException)
            {
                Program.TrackOperation(TelemetryOperation.BurnVideoDvd, TelemetryOutcome.Cancelled, TelemetryMediaCategory.ImageFile, TelemetryFileSystem.VideoDvd, durationSeconds: (int)isoSw.Elapsed.TotalSeconds, errorCategory: TelemetryErrorCategory.Cancelled);
                throw;
            }
            catch (Exception ex)
            {
                Program.TrackOperation(TelemetryOperation.BurnVideoDvd, TelemetryOutcome.Failed, TelemetryMediaCategory.ImageFile, TelemetryFileSystem.VideoDvd, durationSeconds: (int)isoSw.Elapsed.TotalSeconds, errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex));
                throw;
            }
        }

        Console.WriteLine("Starting to write disc using folder \"{0}\"", videoDir);
        using var __ = SystemPowerHelper.PreventSleep("Burning Video DVD");
        var mediaType = TelemetryMappers.MapMediaType(drive!.GetDiscInfo(refresh: false).DiscType);
        var driveManufacturer = TelemetryMappers.MapDriveManufacturer(drive.Vendor, drive.Product);
        var sw = Stopwatch.StartNew();
        try
        {
            burner.BurnAsync(burnOptions, progress).GetAwaiter().GetResult();
            Program.TrackOperation(TelemetryOperation.BurnVideoDvd, TelemetryOutcome.Succeeded, TelemetryMediaCategory.Dvd, TelemetryFileSystem.VideoDvd, durationSeconds: (int)sw.Elapsed.TotalSeconds, mediaType: mediaType, driveManufacturer: driveManufacturer);
            Console.WriteLine("Burning video disc completed.");
        }
        catch (OperationCanceledException)
        {
            Program.TrackOperation(TelemetryOperation.BurnVideoDvd, TelemetryOutcome.Cancelled, TelemetryMediaCategory.Dvd, TelemetryFileSystem.VideoDvd, durationSeconds: (int)sw.Elapsed.TotalSeconds, errorCategory: TelemetryErrorCategory.Cancelled, mediaType: mediaType, driveManufacturer: driveManufacturer);
            throw;
        }
        catch (Exception ex)
        {
            Program.TrackOperation(TelemetryOperation.BurnVideoDvd, TelemetryOutcome.Failed, TelemetryMediaCategory.Dvd, TelemetryFileSystem.VideoDvd, durationSeconds: (int)sw.Elapsed.TotalSeconds, errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex), mediaType: mediaType, driveManufacturer: driveManufacturer);
            throw;
        }
    }

    public static int DvdToMp4(CommandLineOptions options)
    {
        if (!DvdVideoConverter.IsAvailable)
        {
            Console.WriteLine(DvdVideoConverter.InstallHint);
            return -1;
        }

        string? source = options.FilesAndFolders.FirstOrDefault().SourcePath;
        if (string.IsNullOrWhiteSpace(source) && !string.IsNullOrWhiteSpace(options.RawDeviceArg))
        {
            if (DvdVideoConverter.TryExtractDriveLetter(options.RawDeviceArg, out char driveLetter))
            {
                source = DvdVideoConverter.GetDriveSourcePath(driveLetter.ToString());
            }
            else if (short.TryParse(options.RawDeviceArg, out short devIdx))
            {
                BurningEngine.Initialize();
                try
                {
                    var drive = BurningEngine.GetDrive(devIdx);
                    if (drive is not null && !string.IsNullOrWhiteSpace(drive.Letter))
                        source = DvdVideoConverter.GetDriveSourcePath(drive.Letter);
                }
                finally
                {
                    BurningEngine.Uninitialize();
                }
            }
        }

        if (string.IsNullOrWhiteSpace(source))
        {
            Console.WriteLine("Specify a source optical drive (-device:<letter|index>), DVD ISO (-file:<path>), or VIDEO_TS folder (-folder:<path>).");
            return -1;
        }

        string destination;
        if (options.Arguments.TryGetValue("-out", out var outArg) && !string.IsNullOrWhiteSpace(outArg))
        {
            destination = outArg.Trim();
        }
        else if (DvdVideoConverter.TryExtractDriveLetter(source, out char dl))
        {
            string label = DvdVideoConverter.GetSuggestedDriveOutputName(dl.ToString());
            destination = Path.Combine(Environment.CurrentDirectory, label + ".mp4");
        }
        else
        {
            destination = Path.ChangeExtension(Path.GetFullPath(source), ".mp4");
        }

        int titleNumber = options.Arguments.TryGetValue("-title", out var titleArg) && int.TryParse(titleArg, out var t)
            ? Math.Clamp(t, 0, 99)
            : 0;
        int audioOrdinal = options.Arguments.TryGetValue("-audio", out var audioArg) && int.TryParse(audioArg, out var a)
            ? Math.Max(0, a)
            : 0;
        int? subtitleOrdinal = options.Arguments.TryGetValue("-sub", out var subArg) && int.TryParse(subArg, out var s)
            ? Math.Max(0, s)
            : null;
        int crf = options.Arguments.TryGetValue("-crf", out var crfArg) && int.TryParse(crfArg, out var c)
            ? Math.Clamp(c, 0, 51)
            : 21;
        string preset = options.Arguments.TryGetValue("-preset", out var presetArg) && !string.IsNullOrWhiteSpace(presetArg)
            ? presetArg.Trim()
            : "medium";
        bool stereoDownmix = !options.Flags.Contains("-no-downmix");
        bool deinterlace = !options.Flags.Contains("-no-deinterlace");
        var encoder = options.Flags.Contains("-sw") ? DvdVideoEncoder.Software : DvdVideoEncoder.Auto;

        bool isOpticalSource = DvdVideoConverter.TryExtractDriveLetter(source, out char opticalDriveLetter);
        var mediaCategory = isOpticalSource
            ? TelemetryMediaCategory.Dvd
            : TelemetryMediaCategory.ImageFile;
        var mediaType = TelemetryMediaType.None;
        var driveManufacturer = TelemetryDriveManufacturer.None;
        if (isOpticalSource)
        {
            try
            {
                BurningEngine.Initialize();
                try
                {
                    var matchingDrive = BurningEngine.Drives
                        .FirstOrDefault(d => d.Letter.Equals(opticalDriveLetter.ToString(), StringComparison.OrdinalIgnoreCase));
                    if (matchingDrive is not null)
                    {
                        mediaType = TelemetryMappers.MapMediaType(matchingDrive.GetDiscInfo(refresh: false).DiscType);
                        driveManufacturer = TelemetryMappers.MapDriveManufacturer(matchingDrive.Vendor, matchingDrive.Product);
                    }
                }
                finally
                {
                    BurningEngine.Uninitialize();
                }
            }
            catch
            {
                // Telemetry probe must never block DVD-to-MP4 conversion.
            }
        }
        var telemetryEncoder = TelemetryEncoder.None;
        var sw = Stopwatch.StartNew();

        try
        {
            string resolvedEncoder = DvdVideoConverter.ResolveVideoEncoder(encoder);
            telemetryEncoder = TelemetryMappers.MapEncoder(encoder, resolvedEncoder);
            Console.WriteLine("Probing DVD-Video source \"{0}\" (encoder: {1})...", source, resolvedEncoder);
            var info = DvdVideoConverter.ProbeAsync(source, titleNumber).GetAwaiter().GetResult();
            Console.WriteLine("Detected title: {0:hh\\:mm\\:ss}, {1}x{2}, {3} audio, {4} subtitle track(s).",
                info.Duration, info.Width, info.Height, info.AudioTracks.Count, info.SubtitleTracks.Count);

            var mp4Options = new DvdMp4Options
            {
                TitleNumber = titleNumber,
                AudioOrdinal = audioOrdinal,
                SubtitleOrdinal = subtitleOrdinal,
                Crf = crf,
                Preset = preset,
                StereoDownmix = stereoDownmix,
                Deinterlace = deinterlace,
                Encoder = encoder
            };

            int lastPercent = -1;
            var progress = new Progress<DvdMp4Progress>(p =>
            {
                if (!string.IsNullOrWhiteSpace(p.LogLine))
                {
                    Console.WriteLine(p.LogLine);
                }

                if (p.Percent >= 0 && p.Percent != lastPercent)
                {
                    lastPercent = p.Percent;
                    Console.WriteLine("{0}% ({1:0.0}x, {2:0} fps)", p.Percent, p.Speed, p.Fps);
                }
            });

            Console.WriteLine("Converting to \"{0}\"...", destination);
            using var _ = SystemPowerHelper.PreventSleep("Converting DVD to MP4");
            DvdVideoConverter.ConvertAsync(source, destination, info, mp4Options, progress).GetAwaiter().GetResult();
            Program.TrackOperation(TelemetryOperation.DvdToMp4, TelemetryOutcome.Succeeded, mediaCategory, TelemetryFileSystem.Mp4, telemetryEncoder, durationSeconds: (int)sw.Elapsed.TotalSeconds, mediaType: mediaType, driveManufacturer: driveManufacturer);
            Console.WriteLine("DVD to MP4 conversion completed.");
            return 0;
        }
        catch (OperationCanceledException)
        {
            Program.TrackOperation(TelemetryOperation.DvdToMp4, TelemetryOutcome.Cancelled, mediaCategory, TelemetryFileSystem.Mp4, telemetryEncoder, durationSeconds: (int)sw.Elapsed.TotalSeconds, errorCategory: TelemetryErrorCategory.Cancelled, mediaType: mediaType, driveManufacturer: driveManufacturer);
            Console.WriteLine("DVD to MP4 conversion cancelled.");
            return -1;
        }
        catch (Exception ex)
        {
            Program.TrackOperation(TelemetryOperation.DvdToMp4, TelemetryOutcome.Failed, mediaCategory, TelemetryFileSystem.Mp4, telemetryEncoder, durationSeconds: (int)sw.Elapsed.TotalSeconds, errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex), mediaType: mediaType, driveManufacturer: driveManufacturer);
            Console.WriteLine("DVD to MP4 conversion failed: " + ex.Message);
            return -1;
        }
    }

    public static int FinalizeDvd(short deviceIndex, CommandLineOptions options)
    {
        var drive = GetValidDrive(deviceIndex);
        if (drive is null) return -1;

        var service = new DvdFinalizerService();
        Console.WriteLine("Scanning drive {0}:\\ ({1} {2})...", drive.Letter, drive.Vendor, drive.Product);
        var analysis = service.InspectDisc(drive.Letter);

        if (!analysis.HasDisc)
        {
            Console.WriteLine("No disc loaded in drive.");
            return -1;
        }

        Console.WriteLine("Media: {0} | Status: {1} | Track 1 Reserved: {2} ({3} sectors)",
            analysis.MediaProfileName,
            analysis.DiscStatusText,
            analysis.Track1IsBlankReserved ? "Open" : "No",
            analysis.Track1FreeSectors);

        foreach (var title in analysis.Titles)
        {
            Console.WriteLine("  " + title.SummaryLine);
        }

        if (options.Flags.Contains("-scanonly"))
        {
            Console.WriteLine("CanFinalize: {0}{1}",
                analysis.CanFinalize,
                analysis.CanFinalize ? $" (Suggested label: {analysis.SuggestedVolumeLabel})" : $" ({analysis.BlockingReason})");
            return analysis.CanFinalize ? 0 : 1;
        }

        if (!analysis.CanFinalize)
        {
            Console.WriteLine("Cannot finalize disc: " + analysis.BlockingReason);
            return -1;
        }

        string? label = options.Arguments.TryGetValue("-name", out var nameArg) ? nameArg : null;
        bool eject = options.Flags.Contains("-eject");
        bool includePlayAll = options.Flags.Contains("-playall");
        int lastPct = -1;
        var progress = new Progress<BurnProgress>(p =>
        {
            if (p.Percent != lastPct || p.Phase is BurnPhase.ClosingSession or BurnPhase.Completed)
            {
                lastPct = p.Percent;
                Console.WriteLine("{0}% - {1}", p.Percent, p.Message);
            }
        });

        var mediaType = TelemetryMappers.MapMediaType(drive.GetDiscInfo(refresh: false).DiscType);
        var driveManufacturer = TelemetryMappers.MapDriveManufacturer(drive.Vendor, drive.Product);
        var sw = Stopwatch.StartNew();
        try
        {
            var result = service.FinalizeDiscAsync(
                new DvdFinalizationOptions
                {
                    Drive = drive,
                    VolumeLabel = label,
                    EjectAfterFinalize = eject,
                    IncludePlayAllTitle = includePlayAll
                },
                analysis,
                progress).GetAwaiter().GetResult();

            Program.TrackOperation(TelemetryOperation.FinalizeDvd, TelemetryOutcome.Succeeded, TelemetryMediaCategory.Dvd, TelemetryFileSystem.VideoDvd, durationSeconds: (int)sw.Elapsed.TotalSeconds, mediaType: mediaType, driveManufacturer: driveManufacturer);
            Console.WriteLine("Finalized '{0}' ({1} title(s), {2} files, status={3}) in {4:0.1}s.",
                result.VolumeLabel, result.TitlesFinalized, result.FilesMapped, result.DiscStatusAfter, result.Elapsed.TotalSeconds);
            return 0;
        }
        catch (OperationCanceledException)
        {
            Program.TrackOperation(TelemetryOperation.FinalizeDvd, TelemetryOutcome.Cancelled, TelemetryMediaCategory.Dvd, TelemetryFileSystem.VideoDvd, durationSeconds: (int)sw.Elapsed.TotalSeconds, errorCategory: TelemetryErrorCategory.Cancelled, mediaType: mediaType, driveManufacturer: driveManufacturer);
            Console.WriteLine("DVD finalization cancelled.");
            return -1;
        }
        catch (Exception ex)
        {
            Program.TrackOperation(TelemetryOperation.FinalizeDvd, TelemetryOutcome.Failed, TelemetryMediaCategory.Dvd, TelemetryFileSystem.VideoDvd, durationSeconds: (int)sw.Elapsed.TotalSeconds, errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex), mediaType: mediaType, driveManufacturer: driveManufacturer);
            Console.WriteLine("DVD finalization failed: " + ex.Message);
            return -1;
        }
    }

    public static int EditIso(CommandLineOptions options)
    {
        if (!options.Arguments.TryGetValue("-iso", out var isoPath) || string.IsNullOrWhiteSpace(isoPath))
        {
            Console.WriteLine("Error: -iso:<path> is required.");
            return -1;
        }

        if (!File.Exists(isoPath))
        {
            Console.WriteLine("Error: ISO file not found: {0}", isoPath);
            return -1;
        }

        var sw = Stopwatch.StartNew();
        using var session = new IsoEditorSession();
        var telemetryFs = TelemetryFileSystem.None;

        try
        {
            session.Open(isoPath);
            telemetryFs = TelemetryMappers.MapFileSystem(session.Burner.FileSystemType);

            if (session.HasMultipleBootEntries)
            {
                Console.WriteLine("Warning: This ISO has multiple El Torito boot entries ({0}). Saving will only keep the primary boot entry.",
                    session.BootCatalog!.BootableCount);
            }

            if (options.Flags.Contains("-list"))
            {
                Console.WriteLine("Volume: {0}", session.Burner.VolumeName);
                Console.WriteLine("File systems: {0}", session.VolumeInfo?.FileSystemsDisplay ?? "ISO9660");
                Console.WriteLine("Files: {0}, Folders: {1}, Total: {2}",
                    session.Burner.FileCount, session.Burner.FolderCount, FileSizeFormatter.Format(session.Burner.TotalSizeBytes));
                if (session.BootCatalog is not null)
                {
                    foreach (var entry in session.BootCatalog.Entries)
                    {
                        Console.WriteLine("Boot #{0}: {1}, {2}, {3}{4}",
                            entry.Index + 1,
                            entry.PlatformDisplay,
                            entry.EmulationDisplay,
                            FileSizeFormatter.Format(entry.SizeBytes),
                            entry.IsDefault ? " [Default]" : string.Empty);
                    }
                }
                PrintVirtualFolder(session.RootFolder, "");
            }

            if (options.Arguments.TryGetValue("-extract-boot", out var bootOutPath) && !string.IsNullOrWhiteSpace(bootOutPath))
            {
                var primary = session.BootCatalog?.PrimaryEntry;
                if (primary is null)
                {
                    Console.WriteLine("Error: This ISO does not contain an El Torito boot image.");
                    return -1;
                }
                session.ExtractBootImageAsync(primary, bootOutPath).GetAwaiter().GetResult();
                Console.WriteLine("Extracted boot image to: {0}", bootOutPath);
            }

            if (options.Arguments.TryGetValue("-extract", out var extractVirtual) && !string.IsNullOrWhiteSpace(extractVirtual))
            {
                if (!options.Arguments.TryGetValue("-dest", out var destPath) || string.IsNullOrWhiteSpace(destPath))
                {
                    Console.WriteLine("Error: -dest:<path> is required with -extract:<virtualPath>.");
                    return -1;
                }

                var item = session.FindItemByVirtualPath(extractVirtual);
                if (item is null)
                {
                    Console.WriteLine("Error: Item not found in ISO: {0}", extractVirtual);
                    return -1;
                }

                if (item is VirtualFile vf)
                    session.ExtractFileAsync(vf, destPath).GetAwaiter().GetResult();
                else if (item is VirtualFolder vd)
                    session.ExtractFolderAsync(vd, destPath).GetAwaiter().GetResult();

                Console.WriteLine("Extracted '{0}' to '{1}'.", extractVirtual, destPath);
            }

            bool modified = false;

            if (options.Arguments.TryGetValue("-udf", out var udfArg))
            {
                session.Burner.SetFileSystemType(DataFileSystem.Udf);
                session.Burner.UdfVersion = udfArg switch
                {
                    "2.6" => UdfVersion.V2_60,
                    "2.5" => UdfVersion.V2_50,
                    "2.01" => UdfVersion.V2_01,
                    "2.0" => UdfVersion.V2_00,
                    "1.5" => UdfVersion.V1_50,
                    _ => UdfVersion.V1_02
                };
                session.MarkDirty();
                modified = true;
                telemetryFs = TelemetryFileSystem.Udf;
            }
            else if (options.Arguments.TryGetValue("-format", out var formatArg) &&
                     formatArg.Equals("iso", StringComparison.OrdinalIgnoreCase))
            {
                session.Burner.SetFileSystemType(DataFileSystem.IsoJoliet);
                session.MarkDirty();
                modified = true;
                telemetryFs = TelemetryFileSystem.Iso9660Joliet;
            }

            if (options.Arguments.TryGetValue("-name", out var newLabel) && !string.IsNullOrWhiteSpace(newLabel))
            {
                session.Burner.VolumeName = newLabel.Trim();
                session.MarkDirty();
                modified = true;
            }

            if (options.Arguments.TryGetValue("-mkdir", out var mkdirPath) && !string.IsNullOrWhiteSpace(mkdirPath))
            {
                session.Burner.NewFolder(mkdirPath);
                session.MarkDirty();
                modified = true;
            }

            if (options.Arguments.TryGetValue("-remove", out var removeArg) && !string.IsNullOrWhiteSpace(removeArg))
            {
                foreach (var path in removeArg.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var item = session.FindItemByVirtualPath(path);
                    if (item is not null)
                    {
                        session.RemoveItems([item]);
                        modified = true;
                    }
                    else
                    {
                        Console.WriteLine("Warning: Item not found for removal: {0}", path);
                    }
                }
            }

            if (options.Arguments.TryGetValue("-rename", out var renameArg) && !string.IsNullOrWhiteSpace(renameArg))
            {
                int eq = renameArg.IndexOf('=');
                if (eq <= 0 || eq == renameArg.Length - 1)
                {
                    Console.WriteLine("Error: -rename expects <virtualPath>=<newName>.");
                    return -1;
                }
                var oldPath = renameArg[..eq].Trim();
                var newName = renameArg[(eq + 1)..].Trim();
                var item = session.FindItemByVirtualPath(oldPath);
                if (item is null)
                {
                    Console.WriteLine("Error: Item not found for rename: {0}", oldPath);
                    return -1;
                }
                session.RenameItem(item, newName);
                modified = true;
            }

            foreach (var entry in options.FilesAndFolders)
            {
                var target = string.IsNullOrWhiteSpace(entry.TargetPath)
                    ? session.RootFolder
                    : session.Burner.NewFolder(entry.TargetPath);

                if (entry.IsFile)
                {
                    session.AddFile(entry.SourcePath, target);
                    modified = true;
                }
                else if (entry.IsDir)
                {
                    var errors = session.AddDirectory(entry.SourcePath, target);
                    foreach (var err in errors)
                        Console.WriteLine("Warning: Skipping {0} ({1}).", err.FilePath, err.Message);
                    modified = true;
                }
                else
                {
                    Console.WriteLine("Warning: Source not found: {0}", entry.SourcePath);
                }
            }

            if (options.Flags.Contains("-remove-boot"))
            {
                session.ClearBootImage();
                modified = true;
            }
            else if (options.Arguments.TryGetValue("-boot", out var bootPath) && !string.IsNullOrWhiteSpace(bootPath))
            {
                session.SetBootImageFromFile(bootPath);
                modified = true;
            }

            bool hasExplicitOut = options.Arguments.TryGetValue("-out", out var outPath) && !string.IsNullOrWhiteSpace(outPath);
            if (modified || hasExplicitOut)
            {
                string saveTarget = hasExplicitOut ? outPath! : isoPath;
                int lastPct = -1;
                var progress = new Progress<BurnProgress>(p =>
                {
                    if (p.Percent != lastPct || p.Phase == BurnPhase.Completed)
                    {
                        lastPct = p.Percent;
                        Console.WriteLine("{0}% - {1}", p.Percent, p.Message);
                    }
                });

                session.SaveAsync(saveTarget, progress).GetAwaiter().GetResult();
                Console.WriteLine("Saved ISO image to: {0}", saveTarget);
            }

            Program.TrackOperation(
                TelemetryOperation.EditIso,
                TelemetryOutcome.Succeeded,
                TelemetryMediaCategory.ImageFile,
                telemetryFs,
                durationSeconds: (int)sw.Elapsed.TotalSeconds);
            return 0;
        }
        catch (OperationCanceledException)
        {
            Program.TrackOperation(
                TelemetryOperation.EditIso,
                TelemetryOutcome.Cancelled,
                TelemetryMediaCategory.ImageFile,
                telemetryFs,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryErrorCategory.Cancelled);
            Console.WriteLine("ISO edit cancelled.");
            return -1;
        }
        catch (Exception ex)
        {
            Program.TrackOperation(
                TelemetryOperation.EditIso,
                TelemetryOutcome.Failed,
                TelemetryMediaCategory.ImageFile,
                telemetryFs,
                durationSeconds: (int)sw.Elapsed.TotalSeconds,
                errorCategory: TelemetryMappers.MapExceptionToErrorCategory(ex));
            Console.WriteLine("ISO edit failed: " + ex.Message);
            return -1;
        }
    }

    private static void PrintVirtualFolder(VirtualFolder folder, string prefix)
    {
        foreach (var sub in folder.Folders.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            string path = $"{prefix}/{sub.Name}";
            Console.WriteLine("[DIR]  {0}/", path);
            PrintVirtualFolder(sub, path);
        }
        foreach (var file in folder.Files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("[FILE] {0}/{1} ({2})", prefix, file.Name, FileSizeFormatter.Format(file.FileSizeBytes));
        }
    }

    private static int ResolveSpeedKBps(DriveModel drive, CommandLineOptions options)
    {
        if (!options.Arguments.TryGetValue("-speed", out var speedArg))
            return 0;

        foreach (var sp in drive.SupportedWriteSpeeds)
        {
            if (sp.SpeedKBps > 0 &&
                sp.SpeedRatio.ToString().TrimEnd('0').TrimEnd('.') == speedArg.Trim())
            {
                return sp.SpeedKBps;
            }
        }

        return 0;
    }
}
