---
name: interior-review-drawings
description: "室內裝修審查圖說（室裝審查）自動化 SOP：Room 牆心邊界面積分割與面積計算圖、天花材料數量計算、步行距離／重複步距檢討、防火區劃面積檢討文字、Project Information 基本資料寫入。當使用者提到室裝審查、室內裝修許可、面積計算圖、申請面積、天花材料數量、步行距離、重複步距、防火區劃檢討、基本資料／起造人時觸發。"
metadata:
  version: "1.0"
  updated: "2026-12-09"
  created: "2026-12-09"
  references:
    - "建築技術規則建築設計施工編 §79（防火區劃 1500㎡）"
    - "建築技術規則建築設計施工編 §93（步行距離、重複步行距離）"
    - "建築物室內裝修管理辦法（審查圖說）"
  related:
    - room-boundary.md
    - floor-area-review.md
    - fire-rating-check.md
    - corridor-analysis-protocol.md
  referenced_by: []
  tools: [get_room_area_decomposition, get_ceiling_boundaries, create_area_calculation_drafting_view, create_walking_distance_review, create_fire_compartment_review, set_project_information, create_text_note]
  tags: [室裝審查, 室內裝修, interior review, 面積計算, 申請面積, 面積分割, 天花材料, 步行距離, 重複步距, 防火區劃, 基本資料, Project Information]
---

# 室內裝修審查圖說（室裝審查）自動化

> 本檔定義 MCP 工具「怎麼算、怎麼寫」。各圖說的版面、顏色、圖號等繪製原則由使用者自己的圖說準則決定；本檔只收錄工具依賴的共通格式。
> 狀態：工具已通過 C# 編譯（Revit 2022–2027 六個組態）與離線幾何測試，**尚未在 Revit 中實測**。

## 共通格式（工具內建）

| 項目 | 規則 |
|---|---|
| 計算式單位 | m，**固定 2 位小數、不去尾零** |
| 乘號 | 一律 `*` |
| 判定 | 一律 `.....OK`（5 個半形點＋大寫 OK）；不符合時工具輸出 `.....NG` 供人工檢查 |
| 面積結果 | `㎡`；面積計算圖邊長以 **cm** 標註、防火區劃圖邊長以 **m** 標註 |
| 編號 | 分割塊 ①②③…（1–50 用 Unicode 圓圈數字，>50 用 `(n)`）；區劃總和 ⓐⓑⓒ 依序 |
| 面積取整 | 每塊面積＝「已四捨五入至 2 位的尺寸」相乘後再取 2 位，確保計算式可用計算機驗算；合計＝各塊之和 |

## 工具對照

| 工具 | 對應圖說 | 讀/寫 |
|---|---|---|
| `get_room_area_decomposition` | A2 面積計算、A1 室內裝修面積計算 | 唯讀 |
| `create_area_calculation_drafting_view` | A2 面積計算（source=room）、A3 天花材料數量計算（source=ceiling） | 寫入（新 Drafting View） |
| `get_ceiling_boundaries` | A3 天花材料數量計算 | 唯讀 |
| `create_walking_distance_review` | A2 步行距離、重複步距 | 寫入（Text Note） |
| `create_fire_compartment_review` | A2 防火區劃平面圖檢討（裝修前／後） | 寫入（Text Note、分割線） |
| `set_project_information` | A1 基本資料 | 寫入（Project Information，可建參數） |
| `create_text_note`（既有，已擴充） | 任何需要自由文字的地方 | 寫入 |

## 1. 面積分割演算法（get_room_area_decomposition 等共用）

1. **取邊界**：Room 用 `SpatialElementBoundaryOptions.SpatialElementBoundaryLocation = Center`（牆心）；Ceiling 用 `Ceiling.SketchId` 的 Sketch Profile（Revit 2022+ 皆有），取不到時退回底面邊緣；Filled Region 用 `GetBoundaries()`。
2. **前處理**：相連共線邊合併；非直線非圓弧的曲線以折線近似（會產生警告）。
3. **弧段**：
   - 優先以「兩條半徑」取代弧 → 產生 **扇形** `π*r*r*θ/360`（外凸為加、內凹為扣，扣除塊以 `-` 前綴）。
   - 若改成半徑後面積對不上（圓心落在區域外，例如大半徑淺弧），改用「弦」＋ **弓形** `π*r*r*θ/360-弦長*弦心距/2`。
4. **梯形分割**：以掃描線在每個頂點高度切片（even-odd，可處理柱子等內洞），切出的每片是「上下兩邊平行」的梯形；上下相鄰且兩側邊共線者合併。結果分類：兩側皆垂直＝**矩形** `寬*高`；一邊長度 0＝**三角形** `底*高/2`；其餘＝**梯形** `(上底+下底)*高/2`。
5. **方向**：依各邊主要方向（取總長前 6 名）及其 +90° 逐一試算，取「塊數最少、其次非矩形最少」的方向；斜放的房間會自動轉正。可用 `sweepAngleDeg` 強制。
6. **檢核**（對應繪製原則「分割加總＝Room 面積（誤差 <0.01㎡）」）：
   - 分割塊精確面積和 vs 邊界精確面積（Green 定理含弧段）不符 > 0.01 → 警告（邊界自交／重疊）。
   - 以 2 位小數尺寸計算的合計 vs 精確面積差 ≧ 0.01 → 警告（牆心尺寸非整 cm 或大半徑淺弧）。
   - `RevitRoomAreaM2` 依專案面積計算設定（多為牆面），與牆心面積不同屬正常，**不要**拿來比對。

> 分割結果是「可驗算的一種」分法，不保證與人工分法相同。若審查慣例需特定分法，請以 `sweepAngleDeg` 調整或人工修改 Drafting View。

## 2. 面積計算圖（create_area_calculation_drafting_view）

流程：
1. `dryRun: true` 先看計算式與警告。
2. 正式建立：新 Drafting View（預設 `<樓層>_面積計算`，1:100），內容依模型 XY 原位繪製：
   - 外框 Detail Line（`lineStyleName`）＋分割線（`splitLineStyleName`，已扣除與外框重疊的部分，避免重疊線）。
   - 每塊中央圓圈編號：預設 Text Note `①`；若有圓圈編號 Generic Annotation，給 `numberSymbolFamilyName`＋`numberParameterName`。
   - 邊長：Text Note（cm，整數），沿邊置中、朝塊內偏移 2.5 mm（圖面），垂直邊文字轉 90°。三角形／梯形的「高」放在塊內的高度位置。
   - 計算式 Text Note（預設圖形右上）：
     ```
     <樓層> 室裝 申請面積計算：
     1. 12.00*8.50=102.00
     2. 6.00*4.00/2=12.00
     申請面積合計：114.00 ㎡
     ```
   - source=ceiling 時依 Ceiling Type 分組：`<Type 名稱> 面積計算：`…`合計：xx.xx㎡`，編號跨組連續。
3. 合計數值回填 A1 室內裝修面積計算（千分位格式由 A1 表格處理）。

參數重點：`source`、`elementIds`/`levelName`、`viewName`、`existingViewPolicy`（suffix／reuse／error）、`textNoteTypeName`、`labelTextNoteTypeName`、`textX`/`textY`（mm）。

## 3. 天花邊界（get_ceiling_boundaries）

- 回傳每片天花：Type、樓層、高度偏移、邊界來源（sketch / bottom_face）、Revit 面積（HOST_AREA_COMPUTED）、邊界精確面積、分割塊。
- `ByType`：每個 Ceiling Type 的計算式清單與 `合計：xx.xx㎡`。
- 要出圖時改用 `create_area_calculation_drafting_view` 並設 `source: "ceiling"`。

## 4. 步行距離／重複步距（create_walking_distance_review）

前提（使用者繪製）：每條路徑以 Detail Line 繪製並組成 Detail Group，名稱 `步行距離L1`、`步行距離L2`…（可在數字後加 `(往B梯)` 作為標籤，或用 `labels` 參數）。主路徑線型 `步行距離_主路徑`，方向箭頭線型 `步行距離_方向箭頭`（箭頭不計長度）。

演算：
1. 在指定視圖找名稱符合 `<prefix><n>` 的 Group，依 n 排序。
2. 取主路徑線段（找不到主路徑線型時用所有非箭頭線並警告），串成連續路徑；相連共線線段合併成一項。
3. **起點判斷**：路徑兩端中，落在「出口房間」（名稱含 `exitRoomKeywords`，預設 梯／Stair）或不在任何房間者為終點，另一端為起點（居室最深處）。判斷不了時以群組順序為準並警告。
4. 步行距離＝各項（2 位小數）相加：`L1(往B梯): 12.00+15.50+8.25=35.75<50M.....OK`。
5. 重複步距：取**起點所在房間**，路徑線段「在房間內或與房間邊界相交」者**整段**計入（依繪製原則）；`repeatMeasure: "clipped"` 可改為只計房間內長度。輸出 `L1: 12.00<25M.....OK`，多段為 `a+b=c<25M.....OK`。回傳另含每個房間的重疊明細（`RoomOverlaps`）。
6. 限值 `walkingLimitM`（預設 50）、`repeatLimitM`（預設 25）**須依用途與構造確認法規值**；判定為「小於」限值才 OK。

## 5. 防火區劃面積檢討（create_fire_compartment_review）

輸入每個區劃：
- `filledRegionIds`：區劃 Filled Region，工具自動分割，每塊標 `①` 與 `<長>*<寬>=<面積>㎡`、邊長 m（2 位小數），並畫分割線；或
- `pieces`：手動分割塊面積（＋選填算式）；或 `areaM2`：只有總面積。

輸出：
```
ⓐ=①+②+③
=60.00+24.00+16.00
=100.00㎡                     ← 放在該區劃分割塊中心（或 sumX/sumY）
■本層依建築技術規則第79條防火區劃檢討：
區劃一ⓐ=100.00㎡≦1500㎡.....OK
本層申請區劃為區劃二.....OK
```
分割塊編號跨區劃連續；ⓐⓑⓒ 依區劃順序。上限 `limitM2` 預設 1500。

## 6. 基本資料（set_project_information）

| fields 鍵 | 寫入位置 |
|---|---|
| 起造人 / Owner / ClientName | Project Information 內建 Client Name |
| 申請位置 / Address | 內建 Project Address |
| 其他（地號、原核准使用執照號碼、簽證建築師…） | 依名稱尋找；不存在且 `createMissing=true` 時建立**文字型** Project Parameter（Instance，綁 Project Information，群組 Identity Data） |

- 建立參數時使用暫存共用參數檔，完成後還原使用者原本的共用參數檔設定並刪除暫存檔。建出的參數在 Revit 中屬 Shared Parameter（GUID 為新產生）。
- 若要與其他專案共用同一 GUID（例如標題欄 Label 綁定），請先用 `load_shared_parameters` 載入既有共用參數檔，再用本工具寫值（`createMissing: false`）。
- 先 `dryRun: true` 確認現值與將建立的參數。

## 7. 通用文字（create_text_note）

既有工具，已擴充 `textNoteTypeName` / `textNoteTypeId`、`rotationDeg`、`horizontalAlignment`；文字中的 `\n` 轉為 Revit 段落換行。未指定類型時行為與原本相同（專案第一個 TextNoteType）。

## 已知限制

- 未在 Revit 中實測；首次使用請在測試檔先跑 `dryRun` 與小範圍。
- 面積計算圖邊長目前只產生 Text Note，不產生 Dimension（Tick=None 的 Dimension 需依賴可參照的幾何，留待後續）。
- 所有繪製以模型 XY 原位放置；多樓層或多房間的版面排列需人工調整。
- Room 邊界在 Center 模式下會跟隨 Room Bounding 元素（柱、Room Separation Line），內洞（柱）會被扣除。
- 步行距離起點判斷為啟發式；路徑有分岔或斷開時依群組順序加總並警告。
