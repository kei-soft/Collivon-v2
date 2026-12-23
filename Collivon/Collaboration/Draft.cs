using YDotNet.Document;
using YDotNet.Document.Options;

namespace Collivon.Collaboration;

internal sealed class Draft(Page initial)
{
    public Page Base { get; private set; } = initial;
    public Page Latest { get; private set; } = initial;
    public string Text { get; set; } = initial.Text;
    public bool Sending { get; private set; }
    public bool Conflict => Base.Revision != Latest.Revision && !Sending;
    public bool Dirty => Text != Base.Text || Sending || Conflict;

    public Page Begin()
    {
        Sending = true;
        return Base with { Text = Text };
    }

    public void Finish(WriteResult? result)
    {
        Sending = false;
        if (result?.Accepted == true) Base = result.Current;
        Receive(result?.Current ?? Latest);
    }

    public void Receive(Page page)
    {
        if (page.Revision > Latest.Revision) Latest = page;
        if (Sending || Latest.Revision == Base.Revision) return;
        if (Text == Base.Text || Text == Latest.Text) Resolve(Latest.Text);
        else if (Merge(Base.Text, Text, Latest.Text) is string merged) Resolve(merged);
    }

    public void Resolve(string text)
    {
        Text = text;
        Base = Latest;
    }

    internal static (int Start, int End, string Value) Change(string before, string after)
    {
        var i = 0;
        while (i < before.Length && i < after.Length && before[i] == after[i]) i++;
        if (i > 0 && char.IsHighSurrogate(before[i - 1])) i--;
        var j = 0;
        while (j < before.Length - i && j < after.Length - i && before[^(j + 1)] == after[^(j + 1)]) j++;
        if (j > 0 && char.IsLowSurrogate(before[^j])) j--;
        return (i, before.Length - j, after[i..^j]);
    }

    // Reconstruct both edits from the same acknowledged revision. Keep overlapping replacements for review.
    internal static string? Merge(string baseline, string mine, string theirs)
    {
        var a = Change(baseline, theirs);
        var b = Change(baseline, mine);
        if (b.End <= a.Start && (b.Start != a.Start || a.End != a.Start)) (a, b) = (b, a);
        if (a.End > b.Start) return null;
        using var remote = new Doc(new DocOptions { Id = 1, Encoding = DocEncoding.Utf16 });
        using var local = new Doc(new DocOptions { Id = 2, Encoding = DocEncoding.Utf16 });
        var left = remote.Text("text");
        var right = local.Text("text");
        using var r = remote.WriteTransaction();
        using var l = local.WriteTransaction();
        if (baseline.Length > 0) left.Insert(r, 0, baseline);
        l.ApplyV1(r.StateDiffV1(l.StateVectorV1()));
        if (a.End != a.Start) left.RemoveRange(r, (uint)a.Start, (uint)(a.End - a.Start));
        if (a.Value != "") left.Insert(r, (uint)a.Start, a.Value);
        if (b.End != b.Start) right.RemoveRange(l, (uint)b.Start, (uint)(b.End - b.Start));
        if (b.Value != "") right.Insert(l, (uint)b.Start, b.Value);
        l.ApplyV1(r.StateDiffV1(l.StateVectorV1()));
        return right.String(l);
    }
}
