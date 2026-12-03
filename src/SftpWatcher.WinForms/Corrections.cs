using System.Globalization;
using System.Text;
using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

/// <summary>訂正の一覧の 1 行: 取得した後でサーバー側が更新されたので、手元の画像を新しい版に入れ替えた、という記録。</summary>
/// <param name="TimeUtc">入れ替えた時刻。</param>
/// <param name="Name">画像の名前。</param>
/// <param name="OldSha">古い版の内容の指紋 (SHA-256。分からなければ「-」)。</param>
/// <param name="NewSha">新しい版の内容の指紋。</param>
/// <param name="Reason">理由 (Core が書いた文)。</param>
/// <param name="OldVersionPath">古い版を退避した場所 (保存先からの相対パス)。</param>
/// <param name="OperationId">入れ替えの操作の番号。</param>
public sealed record Correction(DateTime TimeUtc, string Name, string OldSha, string NewSha, string Reason, string OldVersionPath, string OperationId)
{
    /// <summary>指紋の先頭 8 桁 (見比べる用。全体は、訂正の一覧のファイルにある)。</summary>
    public static string Short(string sha) => sha.Length > 8 ? sha[..8] : sha;
}

/// <summary>
/// 訂正の一覧 (<c>保存先\.sftpwatcher\corrections.tsv</c>。Core が書く) を読む。画面を持たない純粋な関数。
/// </summary>
/// <remarks>
/// 解析に使った画像が、後から入れ替わっていないかを、人が確かめるためのもの。読むだけで、書き換えない。
/// 形の崩れた行は飛ばす (読めない行があっても、読める行は出す)。
/// </remarks>
public static class CorrectionList
{
    /// <summary>保存先から決まる、訂正の一覧のファイルの場所。</summary>
    public static string PathFor(string localDirectory) =>
        Path.Combine(localDirectory, LocalFileStore.StateDirectoryName, LocalFileStore.CorrectionsFileName);

    /// <summary>訂正の一覧を読む。ファイルが無い・読めないときは空。</summary>
    public static IReadOnlyList<Correction> Read(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return [];
            }

            // Core が書き足している最中でも読めるように、書き込みを許して開く。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return Parse(reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return [];
        }
    }

    /// <summary>訂正の一覧の中身を読む (タブ区切り。# で始まる行は注釈)。</summary>
    public static IReadOnlyList<Correction> Parse(string text)
    {
        var list = new List<Correction>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var fields = line.Split('\t');
            if (fields.Length < 7 || fields[1].Length == 0
                || !DateTime.TryParse(fields[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time))
            {
                continue;
            }

            list.Add(new Correction(time.ToUniversalTime(), fields[1], fields[2], fields[3], fields[4], fields[5], fields[6]));
        }

        return list;
    }

    /// <summary>[一覧をコピー] で写す内容: 入れ替わった画像の名前 (1 行に 1 つ。同じ名前は 1 回だけ)。</summary>
    public static string NamesText(IReadOnlyList<Correction> corrections) =>
        string.Join("\r\n", corrections.Select(c => c.Name).Distinct(StringComparer.Ordinal));
}

/// <summary>
/// 訂正の一覧を、人が読める表で見せる画面 (いつ・どの画像が・なぜ入れ替わったか・古い版の場所)。
/// </summary>
internal sealed class CorrectionsDialog : Form
{
    private readonly IReadOnlyList<Correction> _corrections;
    private readonly ToolTip _toolTip = new() { AutoPopDelay = 20000 };

    public CorrectionsDialog(IReadOnlyList<Correction> corrections, string localDirectory)
    {
        _corrections = corrections;
        Text = "訂正の一覧 — SftpWatcher";
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(760, 420);
        MinimumSize = new Size(560, 300);

        var names = corrections.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count();
        var note = new Label
        {
            Location = new Point(12, 10),
            Size = new Size(736, 66),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            UseMnemonic = false,
            Text = $"取得した後でサーバー側が更新されたので、新しい版に入れ替えた画像です ({names:N0} 枚、{corrections.Count:N0} 回)。\r\n"
                   + "この画像を使った解析は、やり直しが要るかもしれません。古い版は消さずに、保存先の中の「古い版の場所」に残してあります。"
                   + "同じ画像が 2 回以上入れ替わっているときは、上の行 (新しい方) が、いまの版です。\r\n"
                   + $"保存先: {localDirectory}",
        };

        List = new ListView
        {
            Location = new Point(12, 80),
            Size = new Size(736, 290),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
        };
        List.Columns.Add("入れ替えた時刻", 124);
        List.Columns.Add("画像", 130);
        List.Columns.Add("この画像の入れ替え", 150);
        List.Columns.Add("理由", 150);
        List.Columns.Add("古い版の場所 (保存先の中)", 200);
        List.Columns.Add("(確認用の値)", 150);

        // 新しい順。同じ画像が何回も入れ替わっているときは、何回目か、どれがいまの版かを書く。
        var perName = corrections.GroupBy(c => c.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.TimeUtc).ToList(), StringComparer.Ordinal);
        foreach (var c in corrections.OrderByDescending(c => c.TimeUtc))
        {
            var history = perName[c.Name];
            var nth = history.IndexOf(c) + 1;
            var which = history.Count == 1 ? "1 回 (いまの版)"
                : nth == history.Count ? $"{history.Count} 回のうち {nth} 回目 (いまの版)"
                : $"{history.Count} 回のうち {nth} 回目";
            List.Items.Add(new ListViewItem(
            [
                c.TimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                c.Name,
                which,
                c.Reason,
                c.OldVersionPath,
                $"{Correction.Short(c.OldSha)} → {Correction.Short(c.NewSha)}",
            ]));
        }

        var copy = new Button { Text = "一覧をコピー", Location = new Point(12, 380), Size = new Size(120, 28), Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(CorrectionList.NamesText(_corrections));
                copy.Text = "コピーしました";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                // ほかのアプリがクリップボードを使っている。もう一度押せば写せる。
            }
        };
        _toolTip.SetToolTip(copy, "入れ替わった画像の名前を、1 行に 1 つずつ、クリップボードへ写します (解析のやり直しの対象を、メモに貼るため)。");
        var close = new Button { Text = "閉じる", DialogResult = DialogResult.Cancel, Location = new Point(652, 380), Size = new Size(96, 28), Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
        _toolTip.SetToolTip(List, "新しいものが上です。右端の「確認用の値」は、内容から計算した値 (SHA-256 の先頭 8 桁。古い版 → 新しい版) で、違えば内容が違います。ふだんは見なくて構いません。");

        Controls.AddRange([note, List, copy, close]);
        AcceptButton = close;
        CancelButton = close;
    }

    /// <summary>表 (試験と撮影用)。</summary>
    internal ListView List { get; }

    /// <summary>開発用の撮影のときは、開いてもフォーカスを取らない。</summary>
    protected override bool ShowWithoutActivation => Screenshot.Active;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
        }

        base.Dispose(disposing);
    }
}
