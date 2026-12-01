using FastCADStudio.Host;

namespace FastCADStudio;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try { Application.Run(new MainForm(args)); }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "FastCADStudio", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
