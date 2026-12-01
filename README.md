# DwmPdf

高精度タッチパッドでPDFラスタライズを題材に最高の操作感で閲覧できるようにする方法を探るためのアプリ。起動すると 12 ページのサンプルPDFを開く。

## 起動

Windows x64、.NET 10 SDK、Windows SDK 10.0.26100（x64 の fxc.exe とヘッダーを含む）、WinApp CLI を使用する。初回は NuGet パッケージの復元と開発用パッケージの登録が必要。リポジトリ直下で実行する。

```powershell
winapp run DwmPdf -c Release --arch x64 --devtools off --detach
```

既定の描画経路は Composition。DXGI スワップチェーン版は次のコマンドで起動する。`UseDxgiSwapChain=true` がプリプロセッサシンボル `DXGI_SWAP_CHAIN` を定義する。

```powershell
winapp run DwmPdf -c Release --arch x64 -p UseDxgiSwapChain=true --devtools off --detach
```

DXGI 版は Win32 のトップレベル HWND のクライアント領域全体を、1 本のスワップチェーンに描画する。高精度タッチパッドのパン、ピンチ、慣性は Direct Manipulation が処理する。ウィンドウスレッドがタイルを公開して `Present` し、ラスタライズは既存のワーカーが行う。[Microsoft の入力 API 解説](https://learn.microsoft.com/windows/win32/input-precisiontouchpad/precision-touchpad-portal)

- `Ctrl+O` で PDF を開く
- `F11` でボーダーレス全画面を切り替え、`Esc` でウィンドウ表示に戻る
- ホイールまたは矢印キーでスクロール、`Ctrl+ホイール` でズーム、`Ctrl+0` で等倍


## 描画の流れ

- Composition 版では WinUI の `ScrollView` が内部の Composition `InteractionTracker` で移動・拡縮する。コンテンツ直下の Grid が変換を受け、その子の Canvas にタイルの Visual を置く。[Microsoft の解説](https://learn.microsoft.com/windows/apps/develop/ui/controls/scroll-controls)
- 表示要求を最新のものに置き換え、ワーカーは低解像度のページ画像、可視タイル、余白の順に描く。先読みは過去のタイル公開時間の p95 と表示範囲の四辺の移動から予測する。詳細タイルは原則 384 px 角で 1 px の重なりを持ち、公開面の予算は 96 MiB。
- 文字だけの要素Windows組み込みのPDFラスタライザーを使わず PdfPig のバイナリで文字配置とフォント輪郭を読み、Win2D のピクセルシェーダーで二次 Bézier と水平レイの交差を数える。Slug の考え方を使った簡易版で、水平 4 バンドと nonzero winding を使う。各軸 2 倍で描画した不透明面を線形サンプリングで 2×2 平均する。この実装でラスタライズしているとき、UIに**GPU 輪郭**と表示する。[Slug の原論文](https://jcgt.org/published/0006/02/02/)
- それ以外の要素がある場合、例えば画像、透明効果、回転ページ、対応範囲外の文字や命令を含むページをページ単位で担当する。`Windows.Data.Pdf` で必要な矩形を各軸 2 倍で描き、同じタイル公開経路へ渡す。プレビューはどちらのページも `Windows.Data.Pdf` で描く。`Windows.Data.Pdf`でラスタライズしているとき** Windows PDF **と表示する。
- 操作中は文書に固定した格子と切り上げた描画倍率でタイルを再利用する。先読みまで描き終えれば、操作中でも最新の通知位置に対する正確な倍率と画素格子で可視領域を描き直す。停止後はその格子を最優先にする。[座標系と設計図](doc/algorithm.md)
