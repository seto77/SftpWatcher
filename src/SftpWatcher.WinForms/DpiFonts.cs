using System.Runtime.CompilerServices;

namespace SftpWatcher.WinForms;

/// <summary>
/// 表示の拡大率が違う画面へ窓を移したとき (100 % の外付けモニターと 150 % のノート PC の画面の間、など) の、書体の手当て。
/// </summary>
/// <remarks>
/// WinForms は、画面の拡大率が変わるとフォームの書体を拡大し、それを引き継いでいる部品も一緒に拡大する。
/// しかし、個別に書体を指定している部品 (太字の状態の行、等幅のログなど) は、そのままの大きさで取り残される
/// (まわりだけが大きくなり、いちばん目立たせたい状態の行が小さく見える)。ここで、その分を同じ比率で拡大する。
/// アプリを起動した画面の拡大率については、この手当ては要らない (書体はポイントで指定してあり、起動時の拡大率で描かれる)。
/// <para>
/// 拡大した書体は、ここで作ったものだけをここが持ち、次に作り直したとき・部品を破棄したときに解放する
/// (以前は移るたびに作り、古いものを解放していなかった。codex2 の点検、2026-11-27)。画面の設計で指定した元の書体は、
/// 持ち主が別なので解放しない。大きさは、いつも元の書体と元の拡大率から計算する (画面の間を何度往復しても、ずれていかない。
/// 元の拡大率に戻ったら、元の書体そのものに戻す)。
/// </para>
/// </remarks>
internal static class DpiFonts
{
    // 個別に書体を指定している部品ごとの、元の書体と、そのときの拡大率と、ここで作った書体 (元の拡大率のときは null)。
    private sealed class Scaled
    {
        public required Font Original;
        public required int OriginalDpi;
        public Font? Created;
    }

    private static readonly ConditionalWeakTable<Control, Scaled> s_scaled = new();

    /// <summary>
    /// 個別に書体を指定している部品の書体を、拡大率の変化に合わせて拡大・縮小する。フォームの <c>OnDpiChanged</c> から、
    /// <c>base.OnDpiChanged</c> の後 (フォームの書体が新しい大きさになった後) に呼ぶ。画面のスレッドから呼ぶ。
    /// </summary>
    public static void Rescale(Control root, int oldDpi, int newDpi)
    {
        if (oldDpi <= 0 || newDpi <= 0 || oldDpi == newDpi)
        {
            return;
        }

        Visit(root);

        void Visit(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                if (s_scaled.TryGetValue(child, out var scaled) && ReferenceEquals(child.Font, scaled.Created ?? scaled.Original))
                {
                    // 前にも手当てした部品 (書体は、ここが最後に決めたまま)。元の書体から計算し直す。
                    Apply(child, scaled, newDpi);
                }
                else if (!child.Font.Equals(parent.Font))
                {
                    // 親と同じ書体なら、引き継いでいる (WinForms が拡大済み)。違うなら、個別に指定している。
                    // 初めての部品か、画面の側が書体を替えた部品。いまの書体を元として覚え直す (ここで作った前の書体は、もう使われていない)。
                    if (scaled is null)
                    {
                        scaled = new Scaled { Original = child.Font, OriginalDpi = oldDpi };
                        s_scaled.AddOrUpdate(child, scaled);
                        var owned = scaled;
                        child.Disposed += (_, _) => Release(owned);
                    }
                    else
                    {
                        Release(scaled);
                        scaled.Original = child.Font;
                        scaled.OriginalDpi = oldDpi;
                    }

                    Apply(child, scaled, newDpi);
                }
                else if (scaled is not null)
                {
                    // 画面の側が書体の指定をやめた (親から引き継ぐようになった)。ここで作った書体は、もう使われていない。
                    Release(scaled);
                    s_scaled.Remove(child);
                }

                Visit(child);
            }
        }
    }

    // 元の書体を、拡大率 dpi に合わせた大きさにして部品に付ける。ここで作った前の書体は、付け替えた後で解放する。
    private static void Apply(Control control, Scaled scaled, int dpi)
    {
        var previous = scaled.Created;
        if (dpi == scaled.OriginalDpi)
        {
            control.Font = scaled.Original;
            scaled.Created = null;
        }
        else
        {
            var original = scaled.Original;
            var font = new Font(original.FontFamily, original.SizeInPoints * dpi / scaled.OriginalDpi, original.Style, GraphicsUnit.Point, original.GdiCharSet);
            control.Font = font;
            scaled.Created = font;
        }

        previous?.Dispose();
    }

    private static void Release(Scaled scaled)
    {
        scaled.Created?.Dispose();
        scaled.Created = null;
    }

    /// <summary>試験用: この部品の書体を、ここで作ったか (ここが持っていて、解放する書体か)。</summary>
    internal static bool Owns(Control control) =>
        s_scaled.TryGetValue(control, out var scaled) && scaled.Created is { } created && ReferenceEquals(control.Font, created);
}
