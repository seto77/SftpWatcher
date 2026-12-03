using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace SftpWatcher.WinForms;

/// <summary>
/// 受信の速さのグラフ (タスク マネージャーの「ネットワーク」のような、横軸が時間・縦軸が速さの折れ線と、その下の塗り)。
/// 横軸の範囲は <see cref="Range"/> (直近 20 分・5 分・1 分) で選ぶ。
/// 描くのは <see cref="SpeedGraphRenderer"/> で、この部品は描く先と時刻を渡すだけ。
/// </summary>
/// <remarks>
/// 0.5 秒ごとに描き直すので、ちらつかないよう二重バッファで描く。ペンとブラシは描画のたびに作らず、使い回す
/// (夜通しの運転で GDI・USER の資源を増やさないため)。
/// </remarks>
internal sealed class SpeedGraph : Control
{
    private readonly SpeedGraphRenderer _renderer = new();

    public SpeedGraph()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
    }

    /// <summary>描く記録。null のときは枠と目盛りだけ。</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public SpeedHistory? History { get; set; }

    /// <summary>記録が 1 点も無いときに、真ん中に出す文。</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string EmptyText { get; set; } = string.Empty;

    /// <summary>横軸の範囲 (直近の何分を描くか)。変えたら描き直す。</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public SpeedRange Range
    {
        get => _range;
        set
        {
            if (_range != value)
            {
                _range = value;
                Invalidate();
            }
        }
    }

    private SpeedRange _range = SpeedRanges.Default;

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        _renderer.Draw(e.Graphics, ClientRectangle, Font, History, Environment.TickCount64, EmptyText, _range);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _renderer.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// 受信の速さのグラフを描く。画面の部品から切り離してあるので、画面を開かずにオフスクリーンの画像へ描いて試験できる。
/// </summary>
/// <remarks>
/// 配置: 上から、折れ線の欄 (左上に縦軸の上限)、その下に横軸の文字の行 (左「20 分前」「5 分前」「1 分前」・右「いま」)。
/// 文字の高さは書体から測るので、表示の拡大率が変わっても崩れない。
/// 描く点が描く幅のピクセル数より多いとき (20 分の範囲など) は、ピクセルごとに 1 点へまとめてから描く (<see cref="SpeedHistory.Sample"/>)。
/// </remarks>
internal sealed class SpeedGraphRenderer : IDisposable
{
    // タスク マネージャーの「ネットワーク」に近い、落ち着いた茶色。ハイ コントラストのときは、システムの色に従う。
    private static readonly Color LineColor = Color.FromArgb(167, 79, 1);
    private static readonly Color FillColor = Color.FromArgb(60, 167, 79, 1);
    private static readonly Color GridColor = Color.FromArgb(236, 222, 208);
    private static readonly Color BorderColor = Color.FromArgb(205, 170, 135);

    private Pen? _line;
    private Pen? _grid;
    private Pen? _border;
    private SolidBrush? _fill;
    private SolidBrush? _plotBack;
    private bool? _highContrast;
    private PointF[] _points = new PointF[256];
    private long[] _sampleAt = new long[256];
    private float[] _sampleValue = new float[256];
    private bool _disposed;

    /// <summary>横軸の文字 (右端)。</summary>
    public const string RightLabel = "いま";

    /// <summary>折れ線の欄 (横軸の文字の行を除いた部分)。</summary>
    public static Rectangle PlotArea(Rectangle bounds, Font font)
    {
        var labelHeight = TextRenderer.MeasureText(RightLabel, font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Height;
        var height = Math.Max(4, bounds.Height - labelHeight - 2);
        return new Rectangle(bounds.X, bounds.Y, Math.Max(4, bounds.Width - 1), height);
    }

    /// <param name="graphics">描く先 (画面でも画像でもよい)。</param>
    /// <param name="bounds">描く範囲。</param>
    /// <param name="font">目盛りの文字の書体。</param>
    /// <param name="history">描く記録 (null なら枠と目盛りだけ)。</param>
    /// <param name="nowMs">いまの時刻 (<see cref="Environment.TickCount64"/>)。右端がこの時刻になる。</param>
    /// <param name="emptyText">記録が 1 点も無いときに、真ん中に出す文。</param>
    /// <param name="range">横軸の範囲 (直近の何分を描くか)。</param>
    public void Draw(Graphics graphics, Rectangle bounds, Font font, SpeedHistory? history, long nowMs, string emptyText, SpeedRange range = SpeedRanges.Default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (bounds.Width < 8 || bounds.Height < 8)
        {
            return;
        }

        EnsurePalette();

        // 線の太さは、文字の大きさ (表示の拡大率) に合わせる。ペンは作り直さず、太さだけ変える。
        _line!.Width = 1.5f * Math.Max(1f, font.Height / 16f);
        var plot = PlotArea(bounds, font);
        var text = SystemColors.GrayText;
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

        var state = graphics.Save();
        try
        {
            graphics.SmoothingMode = SmoothingMode.None;
            graphics.FillRectangle(_plotBack!, plot);

            // 目盛りの線: 横は 4 等分、縦は範囲ごとの刻み (20 分は 5 分ごと、5 分は 1 分ごと、1 分は 10 秒ごと)。
            for (var i = 1; i < 4; i++)
            {
                var y = plot.Top + plot.Height * i / 4;
                graphics.DrawLine(_grid!, plot.Left, y, plot.Right, y);
            }

            var divisions = SpeedRanges.Divisions(range);
            for (var i = 1; i < divisions; i++)
            {
                var x = plot.Left + plot.Width * i / divisions;
                graphics.DrawLine(_grid!, x, plot.Top, x, plot.Bottom);
            }

            // 縦軸の上限は、選んだ範囲の中の最大から決める。
            var viewMs = SpeedRanges.Ms(range);
            var top = SpeedScale.NiceTop(history?.Peak(nowMs, viewMs) ?? 0);
            if (history is { Count: > 0 })
            {
                graphics.SetClip(new Rectangle(plot.Left + 1, plot.Top + 1, plot.Width - 1, plot.Height - 1));
                DrawSeries(graphics, plot, history, nowMs, viewMs, top);
                graphics.ResetClip();
            }
            else if (emptyText.Length > 0)
            {
                TextRenderer.DrawText(graphics, emptyText, font, plot, text, flags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }

            graphics.SmoothingMode = SmoothingMode.None;
            graphics.DrawRectangle(_border!, plot);

            // 縦軸の上限 (左上)。線と重なっても読めるよう、欄の地の色で下地を塗る。
            var pad = Math.Max(2, font.Height / 6);
            var topText = SpeedScale.FormatTop(top);
            var topSize = TextRenderer.MeasureText(graphics, topText, font, Size.Empty, flags);
            var topBox = new Rectangle(plot.Left + 1, plot.Top + 1, Math.Min(topSize.Width + pad * 2, plot.Width - 2), Math.Min(topSize.Height, plot.Height - 2));
            graphics.FillRectangle(_plotBack!, topBox);
            TextRenderer.DrawText(graphics, topText, font, new Point(topBox.Left + pad, topBox.Top), text, flags);

            // 横軸の文字の行。
            var labelTop = plot.Bottom + 2;
            TextRenderer.DrawText(graphics, SpeedRanges.LeftLabel(range), font, new Point(plot.Left, labelTop), text, flags);
            var rightWidth = TextRenderer.MeasureText(graphics, RightLabel, font, Size.Empty, flags).Width;
            TextRenderer.DrawText(graphics, RightLabel, font, new Point(plot.Right - rightWidth, labelTop), text, flags);
        }
        finally
        {
            graphics.Restore(state);
        }
    }

    /// <summary>
    /// 折れ線と、その下の塗り。間が途切れている所 (監視していなかった間) では、線をつながない。
    /// 範囲の中の点を、描く幅のピクセルごとに 1 点へまとめてから描く (点が多すぎると、描くのが重く、線が潰れるため)。
    /// </summary>
    private void DrawSeries(Graphics graphics, Rectangle plot, SpeedHistory history, long nowMs, long viewMs, double top)
    {
        // 描く先の配列は使い回す (記録の点の数に合わせて、足りないときだけ大きくする)。
        if (_sampleAt.Length < history.Count)
        {
            _sampleAt = new long[history.Capacity];
            _sampleValue = new float[history.Capacity];
        }

        var count = history.Sample(nowMs, viewMs, plot.Width, _sampleAt, _sampleValue);
        if (_points.Length < count + 2)
        {
            _points = new PointF[Math.Max(count, history.Capacity) + 2];
        }

        graphics.SmoothingMode = SmoothingMode.AntiAlias;

        // 0 の線が枠と重ならないよう、上下に少し余白を取る (0 が続いていることが見えるように)。
        var inset = (float)Math.Ceiling(_line!.Width);
        var bottom = plot.Bottom - inset;
        var width = (float)plot.Width;
        var height = Math.Max(1f, plot.Height - inset * 2);
        var segment = 0;
        var previousAt = long.MinValue;
        for (var i = 0; i < count; i++)
        {
            var at = _sampleAt[i];
            var value = _sampleValue[i];
            if (segment > 0 && at - previousAt > SpeedHistory.GapMs)
            {
                FlushSegment(graphics, segment, plot.Bottom);
                segment = 0;
            }

            var x = plot.Right - (float)((nowMs - at) * (double)width / viewMs);
            var y = bottom - (float)(Math.Clamp(value / top, 0, 1) * height);
            _points[segment++] = new PointF(x, y);
            previousAt = at;
        }

        FlushSegment(graphics, segment, plot.Bottom);
    }

    /// <param name="bottom">塗りの下端 (欄の下端。0 の線より下まで塗る)。</param>
    private void FlushSegment(Graphics graphics, int count, float bottom)
    {
        if (count == 0)
        {
            return;
        }

        if (count == 1)
        {
            // 1 点だけ (始めた直後など) は、短い横線にして見えるようにする。
            var p = _points[0];
            graphics.DrawLine(_line!, p.X - 1.5f, p.Y, p.X + 1.5f, p.Y);
            return;
        }

        // 塗り: 折れ線の点に、右下と左下を足した多角形。
        var first = _points[0];
        var last = _points[count - 1];
        _points[count] = new PointF(last.X, bottom);
        _points[count + 1] = new PointF(first.X, bottom);
        graphics.FillPolygon(_fill!, new ReadOnlySpan<PointF>(_points, 0, count + 2));
        graphics.DrawLines(_line!, new ReadOnlySpan<PointF>(_points, 0, count));
    }

    private void EnsurePalette()
    {
        var highContrast = SystemInformation.HighContrast;
        if (_highContrast == highContrast)
        {
            return;
        }

        DisposePalette();
        _highContrast = highContrast;
        _line = new Pen(highContrast ? SystemColors.WindowText : LineColor, 1.5f) { LineJoin = LineJoin.Round };
        _grid = new Pen(highContrast ? SystemColors.GrayText : GridColor, 1f);
        _border = new Pen(highContrast ? SystemColors.WindowText : BorderColor, 1f);
        _fill = new SolidBrush(highContrast ? SystemColors.Highlight : FillColor);
        _plotBack = new SolidBrush(SystemColors.Window);
    }

    private void DisposePalette()
    {
        _line?.Dispose();
        _grid?.Dispose();
        _border?.Dispose();
        _fill?.Dispose();
        _plotBack?.Dispose();
        _line = _grid = _border = null;
        _fill = _plotBack = null;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            DisposePalette();
        }
    }
}
