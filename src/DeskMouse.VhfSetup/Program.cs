using System.Text;

namespace DeskMouse.VhfSetup;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var runner = new VhfSetupRunner(Console.Out, Console.Error);
        return runner.Run(args);
    }
}
