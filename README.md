# CRC3D3.SilhouetteManRoot

BepInEx 插件：CRC 3D 3 男角色剪影显示时，仅让男根保持正常渲染（身体其余部分仍为剪影）。

BepInEx plugin for CRC 3D 3: while a male character is shown in silhouette, only the man-root keeps rendering with its normal material.

CRC 3D 3 用 BepInEx プラグイン：男性キャラのシルエット表示中も、男根のみ通常のマテリアルで描画されます。

---

> ## ⚠️ 重要提示 / Important / 重要なお知らせ
>
> **中文：如果发现男根显示为黑色等材质异常，请尝试调高配置项 `OverlayOffset`（默认 0.001），一般调到 0.002～0.01 即可解决。**
>
> **English: If the man-root appears black or shows other material anomalies, try increasing the `OverlayOffset` config value (default 0.001). Raising it to around 0.002–0.01 usually fixes it.**
>
> **日本語：男根が黒く表示されるなどのマテリアル異常が発生した場合は、設定項目 `OverlayOffset` の値を大きくしてみてください（既定 0.001）。0.002～0.01 程度に上げると解消することがほとんどです。**

---

## 中文

### 功能

- 开启游戏设置「玩家男角色剪影」时，男角色身体按原版渲染为剪影，男根保持正常材质。
- 剪影关闭后自动还原；场景切换、服装更换时自动重建，不残留任何修改。

### 实现方式（简述）

- Harmony 后缀挂接 `TBody.UpdatePlayerSilhouette`，检测剪影状态切换。
- 通过骨骼权重（`chinko*` / `tama*` 骨骼）识别男根网格三角形，构建独立的「叠加渲染器」：
  - 与本体共用同一套骨骼，跟随动画 / IK 变形；
  - 顶点沿法线外扩少许，避免与剪影身体深度冲突（可配置）；
  - 材质为原 shader 的克隆，原 shader 从游戏自身的剪影备份（`m_silhouetteBackup`）恢复。
- 每帧与游戏自身的三角形遮罩同步（男根「收纳」等被隐藏的状态下，叠加层同步隐藏）。
- **不修改**游戏的任何网格 / 材质数据；关闭插件或剪影即完全回到原版行为。

### 安装

1. 前置：BepInEx 5.4.x（游戏本体已附带则无需额外安装）。
2. 将 `CRC3D3.SilhouetteManRoot.dll` 放入 `BepInEx/plugins/`。
3. 启动游戏即可。

### 配置（`BepInEx/config/crc3d3.silhouettemanroot.cfg`）

| 项 | 默认 | 说明 |
|---|---|---|
| Enabled | true | 总开关；false 恢复原版行为 |
| DebugLog | true | 诊断日志（识别 / 应用 / 还原），确认正常后建议关闭 |
| OverlayOffset | 0.001 | 叠加网格沿法线外扩的距离（0～0.02）；男根为黑色等材质异常或边缘闪烁时调大 |

### 编译

- 需要 .NET SDK（目标框架 net472），csproj 以相对路径引用游戏目录中的 DLL：

  ```
  dotnet build -c Release
  ```

- 产物：`bin/Release/CRC3D3.SilhouetteManRoot.dll`

### 说明

- 仅供本地单机游戏使用。

---

## 日本語

### 機能

- ゲーム設定「プレイヤー男性キャラのシルエット表示」が有効なとき、体は通常どおりシルエットで描画され、男根のみ通常のマテリアルで描画されます。
- シルエットをオフにすると自動的に元へ戻り、シーン切替・衣装変更時も自動で再構築されます。ゲームデータへの変更は残りません。

### 実装の概要

- Harmony で `TBody.UpdatePlayerSilhouette` をフックし、シルエット状態の切り替えを検出します。
- ボーンウェイト（`chinko*` / `tama*` ボーン）から男根メッシュを識別し、専用の「オーバーレイ SkinnedMeshRenderer」を構築します：
  - 本体と同じボーンを共用し、アニメーション / IK に追従；
  - 頂点を法線方向にわずかにオフセットし、シルエット本体との深度競合（Zファイティング）を回避（設定可能）；
  - マテリアルは、ゲーム自身のシルエットバックアップから復元したオリジナルシェーダーのクローンです。
- ゲーム側の三角形マスクと毎フレーム同期（男根が「しまう」状態などで隠される場合は、オーバーレイも同期して非表示）。
- ゲームのメッシュ / マテリアルは**一切変更しません**。オフにすれば完全に本来の挙動へ戻ります。

### インストール

1. 前提：BepInEx 5.4.x（本体に同梱済みなら追加不要）。
2. `CRC3D3.SilhouetteManRoot.dll` を `BepInEx/plugins/` にコピー。
3. ゲームを起動。

### 設定（`BepInEx/config/crc3d3.silhouettemanroot.cfg`）

| 項目 | 既定値 | 説明 |
|---|---|---|
| Enabled | true | 機能のオン / オフ。false で本来の動作に戻す |
| DebugLog | true | 診断ログ。動作確認後は false を推奨 |
| OverlayOffset | 0.001 | オーバーレイ頂点の法線オフセット（0～0.02）。男根が黒くなるなどの異常や縁のちらつきが出る場合は大きくする |

### ビルド

- .NET SDK が必要（ターゲット net472）。csproj はゲームフォルダ内の DLL を相対パスで参照します：

  ```
  dotnet build -c Release
  ```

---

## English

### Feature

When the game's "player male silhouette" option is enabled, the male body renders as the vanilla silhouette while the man-root (genital mesh) keeps rendering with its normal material.

Everything is restored automatically when the silhouette is turned off, and rebuilt on scene changes / outfit changes. No modifications are left behind.

### How it works (brief)

- Harmony postfix on `TBody.UpdatePlayerSilhouette` to track silhouette state.
- Man-root triangles are identified via bone weights (`chinko*` / `tama*` bones) and rendered by a dedicated overlay `SkinnedMeshRenderer`:
  - shares the body's bones, follows animation / IK deformation;
  - vertices offset slightly along normals to avoid depth fighting against the silhouette body (configurable);
  - material cloned with the original shader restored from the game's own silhouette backup (`m_silhouetteBackup`).
- Triangle visibility is re-synced every frame with the game's own tri-mask (e.g. when the game hides the man-root in the "tucked" state, the overlay hides too).
- **No** game meshes or materials are modified; disabling the plugin or the silhouette fully restores vanilla behavior.

### Install

1. Requires BepInEx 5.4.x (bundled with the game).
2. Drop `CRC3D3.SilhouetteManRoot.dll` into `BepInEx/plugins/`.

### Config (`BepInEx/config/crc3d3.silhouettemanroot.cfg`)

| Key | Default | Description |
|---|---|---|
| Enabled | true | Master switch; false restores vanilla behavior |
| DebugLog | true | Diagnostic logging; recommended to turn off once confirmed working |
| OverlayOffset | 0.001 | Normal-direction offset of the overlay (0–0.02); increase if the man-root appears black or edges flicker |

### Build

- Requires the .NET SDK (target framework net472); the csproj references DLLs from the game folder via relative paths:

  ```
  dotnet build -c Release
  ```

- Output: `bin/Release/CRC3D3.SilhouetteManRoot.dll`

---

*For local, single-player use only.／仅供本地单机使用。／ローカルのシングルプレイヤー専用。*
