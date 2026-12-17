using System.Text;

namespace DeskMouse.Core.Config;

/// <summary>同目录临时文件 + 替换的原子写入辅助（配置文件与运行时状态共用）。</summary>
internal static class AtomicFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 先写 <c>&lt;path&gt;.tmp</c> 并刷盘，再原子替换目标文件。
    /// 中途失败时旧文件保持完整；成功后不会留下 .tmp。
    /// </summary>
    public static void WriteAllText(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = path + ".tmp";
        var bytes = Utf8NoBom.GetBytes(content);
        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }

        try
        {
            if (File.Exists(path))
            {
                // Replace 会对目标做原子替换；ignoreMetadataErrors 兼容部分网络盘/自定义文件系统。
                File.Replace(tempPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tempPath, path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // 少数文件系统不支持 Replace，退回 Move(overwrite)。同一目录内仍是原子替换语义。
            if (File.Exists(tempPath))
            {
                File.Move(tempPath, path, overwrite: true);
            }
            else
            {
                throw;
            }
        }
    }
}
