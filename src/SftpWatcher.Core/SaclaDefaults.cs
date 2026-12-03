namespace SftpWatcher.Core;

/// <summary>
/// SACLA HPC 向けの既定値。
/// リモートのフォルダは、施設側のディレクトリ構成が変わっても困らないよう、番号から組み立てずに画面で選ぶ。
/// </summary>
public static class SaclaDefaults
{
    public const string Host = "xhpcfep.hpc.spring8.or.jp";
    public const int Port = 22;
}
