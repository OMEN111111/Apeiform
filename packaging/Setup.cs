using System;
using System.Globalization;
using System.Windows.Forms;

internal static class Setup
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var wizard = new SetupWizard())
            {
                Application.Run(wizard);
                return wizard.ExitCode;
            }
        }

        try
        {
            if (args.Length != 2 || args[0] != "--install-to")
                throw new ArgumentException("Usage: Setup.exe --install-to <new, empty, or existing Apeiform directory>");
            SetupInstall.Install(args[1], null);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    internal static string Text(string chinese, string english)
    {
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? chinese : english;
    }
}
