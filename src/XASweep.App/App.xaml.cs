using System.IO;
using System.Reflection;
using System.Windows;
using Application = System.Windows.Application;

namespace XASweep.App;

public partial class App : Application
{
    public static string ProductVersion => typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "Unknown";
    public static SmokeProfile? VerificationProfile { get; private set; }
    public static string DataDirectory => VerificationProfile?.DataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XA Sweep");

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length == 2 && e.Args[0] == "--smoke-profile") VerificationProfile = SmokeProfile.Read(e.Args[1]);
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            string details;
            try
            {
                Directory.CreateDirectory(DataDirectory);
                var logPath = Path.Combine(DataDirectory, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log");
                File.WriteAllText(logPath, args.Exception.ToString());
                details = "Details saved in " + logPath;
            }
            catch (Exception logError) when (logError is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                details = "Crash details could not be saved: " + logError.Message;
            }
            if (VerificationProfile != null) { Shutdown(1); return; }
            System.Windows.MessageBox.Show(args.Exception.Message + "\n" + details, "XA Sweep", MessageBoxButton.OK, MessageBoxImage.Error);
        };
        base.OnStartup(e);
    }
}
