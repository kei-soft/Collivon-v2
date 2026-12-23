using System.IO;
using System.Text;

namespace Collivon;

internal sealed class TextFile
{
    private const int Limit = 1_048_576;
    private readonly string folder;
    private readonly Encoding encoding;
    private byte[] original;
    public string Path { get; }
    public string Text { get; private set; }
    public string Format => encoding.WebName + (encoding.Preamble.IsEmpty ? "" : " BOM");

    public TextFile(string folder, string path)
    {
        this.folder = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));
        Path = System.IO.Path.GetFullPath(path);
        using var file = Open();
        original = Read(file);
        encoding = Detect(original);
        Text = Decode(original, encoding);
    }

    private FileStream Open()
    {
        for (var item = Path; !folder.Equals(item, StringComparison.OrdinalIgnoreCase);
             item = System.IO.Path.GetDirectoryName(item))
            if (item == null || File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("프로젝트 외부 경로와 링크는 열 수 없습니다.");
        return File.Open(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    private static byte[] Read(FileStream file)
    {
        if (file.Length > Limit) throw new IOException("1 MB 이하의 텍스트 파일만 열 수 있습니다.");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static readonly Encoding[] Formats =
    [
        new UTF8Encoding(true, true), new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true), new UTF8Encoding(false, true)
    ];

    private static Encoding Detect(byte[] bytes) => Formats.First(format => bytes.AsSpan().StartsWith(format.Preamble));

    internal static string Decode(byte[] bytes, Encoding? format = null)
    {
        format ??= Detect(bytes);
        try
        {
            var text = format.GetString(bytes.AsSpan(format.Preamble.Length));
            if (text.Contains('\0')) throw new IOException("바이너리 파일입니다.");
            return text;
        }
        catch (DecoderFallbackException) { throw new IOException("UTF-8 또는 BOM이 있는 유니코드 파일만 지원합니다."); }
    }

    public void Save(string text, string? copy = null)
    {
        if (text.Contains('\0') || encoding.GetByteCount(text) + encoding.Preamble.Length > Limit)
            throw new IOException("1 MB 이하의 텍스트만 저장할 수 있습니다.");
        byte[] bytes = [.. encoding.Preamble, .. encoding.GetBytes(text)];
        var temp = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(copy ?? Path)!, System.IO.Path.GetRandomFileName());
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                output.Write(bytes);
                output.Flush(true);
            }
            if (copy != null) { File.Move(temp, copy); return; }
            using var current = Open();
            if (!Read(current).AsSpan().SequenceEqual(original))
                throw new IOException("다른 작업에서 파일을 변경했습니다. 사본을 저장하거나 다시 불러오세요.");
            File.Replace(temp, Path, null);
            original = bytes;
            Text = text;
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }
}
