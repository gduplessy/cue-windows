// Windows-only (plan 024): version, the MIT license and third-party notices, read from the install folder.

using System.IO;
using System.Windows;
using Cue.App.Updates;

namespace Cue.App.About;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        Heading.Text = $"Cue v{UpdateIdentity.Version}";
        Licenses.Text = LicenseText(AppContext.BaseDirectory);
    }

    public static string LicenseText(string directory) =>
        Read(directory, "LICENSE.txt") + "\n\n" + Read(directory, "THIRD_PARTY_NOTICES.md");

    private static string Read(string directory, string name)
    {
        try
        {
            return File.ReadAllText(Path.Combine(directory, name));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return $"{name} is missing from this installation.";
        }
    }
}
