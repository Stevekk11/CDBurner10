using System.Runtime.InteropServices;
using CDBurner10.Core.Audio;
using CDBurner10.Core.Burning;
using CDBurner10.Core.Settings;
using CDBurner10.Core.Telemetry;
using CDBurner10.Core.Utilities;

namespace CDBurner10.Cli;

internal static class Program
{
    private static TelemetryServiceManager? _telemetry;

    internal static void TrackOperation(
        TelemetryOperation operation,
        TelemetryOutcome outcome,
        TelemetryMediaCategory mediaCategory = TelemetryMediaCategory.None,
        TelemetryFileSystem fileSystem = TelemetryFileSystem.None,
        TelemetryEncoder encoder = TelemetryEncoder.None,
        int durationSeconds = 0,
        bool isVerifyEnabled = false,
        TelemetryErrorCategory errorCategory = TelemetryErrorCategory.None,
        TelemetryMediaType mediaType = TelemetryMediaType.None,
        TelemetryDriveManufacturer driveManufacturer = TelemetryDriveManufacturer.None,
        TelemetryAudioMode audioMode = TelemetryAudioMode.None,
        TelemetryFailureStage failureStage = TelemetryFailureStage.None)
    {
        _telemetry?.TrackOperationCompleted(new TelemetryOperationRecord(
            AppLaunchSource.Cli,
            operation,
            outcome,
            mediaCategory,
            fileSystem,
            encoder,
            durationSeconds,
            isVerifyEnabled,
            IsLanExecution: false,
            errorCategory,
            mediaType,
            driveManufacturer,
            audioMode,
            failureStage));
    }

    private static int Main(string[] args)
    {
        SettingsService.Default.Load();

        CommandLineOptions options;
        try
        {
            options = new CommandLineOptions(args);
        }
        catch (ArgumentNullException)
        {
            Console.WriteLine("No command line arguments given.");
            return 0;
        }
        catch (ArgumentException ex)
        {
            Console.WriteLine("The following command line argument is invalid: " + ex.ParamName);
            return 0;
        }

        _telemetry = new TelemetryServiceManager(SettingsService.Default);
        _telemetry.TrackAppLaunched(new TelemetryLaunchInfo(
            AppLaunchSource.Cli,
            UpdateCheckService.FormatShortVersion(UpdateCheckService.GetCurrentVersion()),
            TelemetryMappers.GetSafeOsVersion(),
            TelemetryMappers.NormalizeLocale(SettingsService.Default.Current.AppLanguage),
            SettingsService.Default.IsPortableMode));

        try
        {
            if (options.Command == CliCommand.DvdToMp4)
            {
                return Commands.DvdToMp4(options);
            }

            if (options.Command == CliCommand.EditIso)
            {
                return Commands.EditIso(options);
            }

            try
            {
                BurningEngine.Initialize();
                options.ResolveDeviceIndex();

                switch (options.Command)
                {
                    case CliCommand.ListDrives:
                        Commands.ListDrives(options.Flags);
                        break;
                    case CliCommand.Erase:
                        Commands.Erase(options.DeviceIndex);
                        break;
                    case CliCommand.Load:
                        Commands.Load(options.DeviceIndex);
                        break;
                    case CliCommand.BurnData:
                        Commands.BurnData(options.DeviceIndex, options);
                        break;
                    case CliCommand.BurnAudio:
                        Commands.BurnAudio(options.DeviceIndex, options);
                        break;
                    case CliCommand.BurnVideo:
                        Commands.BurnVideo(options.DeviceIndex, options);
                        break;
                    case CliCommand.BurnIso:
                        Commands.BurnIso(options.DeviceIndex, options);
                        break;
                    case CliCommand.WaitForDisc:
                        Commands.WaitForDisc(options.DeviceIndex);
                        break;
                    case CliCommand.Finalize:
                        return Commands.FinalizeDvd(options.DeviceIndex, options);
                    default:
                        Commands.Eject(options.DeviceIndex);
                        break;
                }
            }
            catch (ArgumentException ex)
            {
                Console.WriteLine("The following command line argument is invalid: " + ex.ParamName);
                return 0;
            }
            catch (COMException ex)
            {
                Console.WriteLine("An error (" + ex.ErrorCode.ToString("X") + ") occured while executing the command: " + ex.Message);
                return ex.ErrorCode;
            }
            finally
            {
                BassAudioEngine.Shutdown();
                BurningEngine.Uninitialize();
            }

            return 0;
        }
        finally
        {
            try
            {
                _telemetry?.FlushAndShutdownAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            }
            catch
            {
            }

            _telemetry = null;
        }
    }
}
