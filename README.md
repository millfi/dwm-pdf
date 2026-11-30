# DwmPdf

高精度タッチパッドで PDF の二本指スクロール、慣性、ピンチズームを試す Windows 用プロトタイプ。起動すると 12 ページの検体を開く。「PDF を開く」または Ctrl+O で手元の PDF に切り替えられる。

## 起動

Windows x64、.NET 10 SDK、Windows SDK 10.0.26100（x64 の fxc.exe とヘッダーを含む）、WinApp CLI を使用する。初回は NuGet パッケージの復元と開発用パッケージの登録が必要。リポジトリ直下で実行する。

```powershell
winapp run DwmPdf -c Release --arch x64 --devtools off --detach
```

既定の描画経路は Composition。DXGI スワップチェーン版は次のコマンドで起動する。`UseDxgiSwapChain=true` がプリプロセッサシンボル `DXGI_SWAP_CHAIN` を定義する。

```powershell
winapp run DwmPdf -c Release --arch x64 -p UseDxgiSwapChain=true --devtools off --detach
```

DXGI 版は `ScrollView` のスクロール・ズーム位置を受け取り、同じタイルを GPU 上で子 HWND のスワップチェーンに描画して `Present` する。入力と慣性は引き続き `ScrollView` が担当する。子 HWND がビューポートを覆うため、DXGI 版ではスクロールバーを非表示にしている。

## タッチパッドで確認する

| 操作 | 見るところ |
| --- | --- |
| 1 ページ目の「B8g」の穴を中心にピンチし、指を止める | 中心点が指に追従し、停止後に輪郭が現在倍率の解像度に戻る。右上の倍率ボタンで等倍に戻せる。 |
| 「描画遅延 200 ms」を有効にして、新しいページへ二本指でフリックし、すぐ逆方向へ戻る | タイル 1 枚ごとに描画開始を遅らせる。既に表示済みの文字はその間も移動する。先読みを越えた場合はプレビューまたは紙面の出る範囲を確認する。 |
| 3 ページ目の斜線を横切ってピンチし、4 ページ目までスクロールする | タイル境界の白線・段差、半透明円と画像の重なり、回転とトリミングを確認する。 |

上部には表示中央のページ番号と、そのページで詳細タイルを描いた経路を表示する。操作中のページ番号は非同期通知に従う。タッチパッドの体感は描画遅延を切った状態でも比較する。

## 描画の流れ

- Composition 版では WinUI の `ScrollView` が内部の Composition `InteractionTracker` で移動・拡縮する。コンテンツ直下の Grid が変換を受け、その子の Canvas にタイルの Visual を置く。[Microsoft の解説](https://learn.microsoft.com/windows/apps/develop/ui/controls/scroll-controls)
- 表示要求を最新のものに置き換え、ワーカーは低解像度のページ画像、可視タイル、余白の順に描く。先読みは過去のタイル公開時間の p95 と表示範囲の四辺の移動から予測する。詳細タイルは原則 384 px 角で 1 px の重なりを持ち、公開面の予算は 96 MiB。
- **GPU 輪郭** は PdfPig のバイナリで文字配置とフォント輪郭を読み、Win2D のピクセルシェーダーで二次 Bézier と水平レイの交差を数える。Slug の考え方を使った簡易版で、水平 4 バンドと nonzero winding を使う。各軸 2 倍で描画した不透明面を線形サンプリングで 2×2 平均する。[Slug の原論文](https://jcgt.org/published/0006/02/02/)
- **Windows PDF** は画像、透明効果、回転ページ、対応範囲外の文字や命令を含むページをページ単位で担当する。`Windows.Data.Pdf` で必要な矩形を各軸 2 倍で描き、同じタイル公開経路へ渡す。プレビューはどちらのページも Windows PDF で描く。
- 操作中は文書に固定した格子と切り上げた描画倍率でタイルを再利用する。先読みまで描き終えれば、操作中でも最新の通知位置に対する正確な倍率と画素格子で可視領域を描き直す。停止後はその格子を最優先にする。[座標系と設計図](doc/algorithm.md)

## 手動レンダリング比較

検体は [gesture-lab.pdf](manual/cases/gesture-lab.pdf)。[文字輪郭](manual/reference/gesture-lab-p01.png)、[細線・画像・透明](manual/reference/gesture-lab-p03.png)、[回転・CropBox](manual/reference/gesture-lab-p04.png) の参照 PNG を同梱する。参照は 96 dpi。表示倍率 100% でもモニターの拡大率によって物理画素数は変わる。

参照を再生成するときだけ次を実行する。スクリプトは固定版の [Poppler for Windows](https://github.com/oschwartz10612/poppler-windows/releases/tag/v26.09.0-0) を `.tools` に取得し、アーカイブの SHA-256 を照合して `pdftoppm` を呼ぶ。ビューアーのビルドと起動はこの手順から独立している。

```powershell
.\manual\Render-Reference.ps1
.\manual\Render-Reference.ps1 -Pdf C:\samples\paper.pdf -Pages 1,4
```
