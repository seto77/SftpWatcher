# 第三者のソフトウェア

SftpWatcher の配布物 (`SftpWatcher.exe`) には、次のソフトウェアが含まれます。いずれも MIT ライセンスです。

| ソフトウェア | バージョン | 著作権者 | ライセンス |
| --- | --- | --- | --- |
| [SSH.NET](https://github.com/sshnet/SSH.NET) | 2026.0.1 | Renci, Oleg Kapeljushnik, Gert Driesen and contributors | MIT |
| [BouncyCastle.Cryptography](https://www.bouncycastle.org/csharp/) | 2.7.0 | The Legion of the Bouncy Castle Inc. | MIT |
| Microsoft.Extensions.Logging.Abstractions / Microsoft.Extensions.DependencyInjection.Abstractions | 8.0.x | .NET Foundation and Contributors | MIT |
| [.NET ランタイム・Windows Forms](https://github.com/dotnet) (自己完結型の配布に同梱) | 10.0 | .NET Foundation and Contributors | MIT |

## MIT License

```text
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

<!-- 開発者向け (この注記は、アプリの [このソフトについて] の画面には出ません):
依存パッケージを更新したときは、`dotnet list src/SftpWatcher.WinForms package --include-transitive` で一覧を確かめ、この表を合わせてください。 -->

