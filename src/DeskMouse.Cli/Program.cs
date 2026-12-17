using System.Text;

namespace DeskMouse.Cli;

/// <summary>
/// 纯控制台入口：只负责把控制台输入输出编码初始化为无 BOM 的 UTF-8，
/// 然后把参数原样转交给可单元测试的 <see cref="CliCommandRunner"/>。
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        // 不使用 Encoding.UTF8 的 BOM：重定向读取 stdout 的 JSON 解析器会因 BOM 失败。
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = utf8NoBom;
        Console.InputEncoding = utf8NoBom;

        var runner = new CliCommandRunner(Console.Out, Console.Error);
        return runner.Run(args);
    }
}
