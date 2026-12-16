---
name: interior-review-drawings
description: "室內裝修審查圖說（室裝審查）自動化 SOP：Room 牆心邊界面積分割與面積計算圖、天花材料數量計算、步行距離／重複步距檢討、防火區劃面積檢討文字、Project Information 基本資料寫入。當使用者提到室裝審查、室內裝修許可、面積計算圖、申請面積、天花材料數量、步行距離、重複步距、防火區劃檢討、基本資料／起造人時觸發。"
metadata:
  version: "1.0"
  updated: "2026-12-15"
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
  tools: [get_room_area_decomposition, get_ceiling_boundaries, create_area_calculation_drafting_view, create_walking_distance_review, create_egress_walking_distance_review, match_rooms_across_phases, create_partition_wall_review, tag_doors_windows_in_view, create_door_window_brief_schedules, create_scope_wall_legend, create_fire_compartment_review, set_project_information, create_text_note]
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
| `create_egress_walking_distance_review` | A2 步行距離、重複步距（自動路徑） | 寫入（Detail Line、Group、Text Note）；`dryRun` 唯讀 |
| `match_rooms_across_phases` | A2 裝修範圍（裝修後申請範圍帶入） | 唯讀；`apply:true` 寫 Room 參數 |
| `create_partition_wall_review` | A2 隔間牆尺寸標記、數量計算 | 寫入（參照線、Dimension、Text Note Group）；`dryRun` 唯讀 |
| `tag_doors_windows_in_view` | A2 門窗標籤 | 寫入（Door/Window Tag）；`dryRun` 唯讀 |
| `create_door_window_brief_schedules` | A2 門窗標籤（D/W/DW 簡表） | 寫入（Schedule）；`dryRun` 唯讀 |
| `create_scope_wall_legend` | A2 裝修範圍、隔間牆圖例表格 | 寫入（複製 Legend、Detail Line、Filled Region、Legend Component、Text Note）；`dryRun` 唯讀 |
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

## 4b. 自動步行距離（create_egress_walking_distance_review，已在 Revit 實測）

前提：房間實例參數 `室裝申請範圍` 與 `居室` 皆為 Yes 為起點居室；門 **Instance** Yes/No 參數 `逃生門`=Yes 為終點（以 `load_shared_parameters` 綁定 Doors Instance）。視圖須為裝修後階段平面圖。

演算：
1. 起點居室＝視圖中可見（符合視圖階段）且兩參數皆勾選的 Room。指定 roomIds 時同樣適用；路徑忽略家具與家具系統，全程以直線段連接。
2. 終點＝逃生門＋樓梯（`useStairs`，預設 true：符合視圖階段、抵達本層的 Stairs，往上梯段起點前 0.3m／往下梯段終點後 0.3m；出口名用該點 Room 名含「梯」者，否則 Mark；與同名梯間逃生門重複時保留門）。逃生門取沿 FacingOrientation 兩側各取「半牆厚＋0.3m」的點，選不在起點居室內的一側（梯間 Room 優先）。出口名稱：該側 Room 名含「梯」用室名，否則用門 Mark。
3. 候選起點＝居室邊界（Finish）角點；路徑計算暫以往房心內縮 `startInsetM`（預設 0.3m）的點代替，繪製時起點移回邊界角點（房間位置點僅在無角點候選時備用並警告）；`PathOfTravel.FindShortestPaths` 一次求每點到最近逃生門的最短路徑（自動繞過牆與障礙物），每間取最長者（最深處）。
4. 路徑簡化：可通行範圍＝室內 Room 淨邊界（Finish）∪ 門洞矩形 − 柱外框；任兩點直線落在範圍外 ≤5cm 即直連（最薄隔間牆 11cm 不會誤通過），只保留穿門、繞牆柱的折角；回傳 `BendOutsideM`（每個保留折點若直連會落在範圍外的長度）供校對。輸出 `L1(<房號>往<出口>): a+b=c<50M.....OK`；重複步距同第 4 節（起點居室內或相交線段）。
5. 複數逃生口：從同一起點對其他逃生門再求一次，於路徑第一個離開居室的點畫長 `arrowLengthM`（預設 1.5m）方向線＋空心三角箭頭（線型 `步行距離_方向箭頭`）。
6. 繪製：主路徑 Detail Line（`步行距離_主路徑`）、箭頭、起點 `L<n>` 文字、每段中點長度標註（`labelSegments` 預設 true，m 2 位小數、與線段平行；`segmentLabelSuffix` 後綴），組成 Group `<樓層>_步行距離L<n>(<房號>往<出口>)`（GroupType 名全專案唯一，故含樓層）；`clearExisting` 先刪同前綴舊 GroupType。檢討 Text Note 放在路徑右側或 `textX/textY`。
7. `dryRun:true` 只回傳路徑、長度與檢討文字，不建立元素。
8. 線型不存在時（`createMissingLineStyles`，預設 true）建立 Lines 子類別：主路徑紅色線寬 5、箭頭紅色線寬 2；既有線型不修改。
9. 外開逃生門（室內碰不到門扇）：終點改取門洞室內側邊緣（由室內側目的點朝門中心直走、仍在室內範圍內的最遠點），Warnings 註記。
10. 障礙實體（室外＋中庭）逐圈布林建立：外框減去偶數層室內輪廓、補回奇數層孔洞；先清除共線與近重合點、略過 <0.01㎡ 碎圈，單圈失敗只警告。
11. 重跑只清舊 Group，不清舊檢討 Text Note，需手動刪除。
9. 裁剪框外的出口自動排除（Path of Travel 對裁剪框外的點無解）；全部路徑失敗時以 `PathOfTravel.Create`（交易回滾）回傳各組 `PathOfTravelCalculationStatus` 於 `Diagnostics`。

## 4c. 跨階段房間比對（match_rooms_across_phases，未在 Revit 實測）

用途：使照階段與裝修後階段兩套 Room 同樓層並存時，把使照 Room 的 `室裝申請範圍`=Yes 依重疊面積帶到裝修後 Room。
- 以 Room 邊界（Finish）多邊形，在兩者 bbox 交集內以 0.05m 格網取格心計數求重疊面積（不用 Solid Boolean：邊界含 1~6mm 極短邊時 Boolean 失敗回傳 0）。
- 比例＝與來源 Yes Room 的重疊面積 ÷ 目標 Room 面積；≥ `threshold`（預設 0.05，部分重疊即整間 Yes）→ Yes，≥ `reviewMin`（預設 0.01）→ 需確認，其餘 No。
- `SourceCoverage` 列出被目標 Room 覆蓋 < 95% 的來源 Yes Room（可能缺 Room）。
- 預設唯讀；`apply:true` 寫入提案 Yes（`setNoForUnmatched` 另把無重疊的 Yes 改 No）。

## 4d. 隔間牆尺寸標記、數量計算（create_partition_wall_review，未在 Revit 實測）

- 選牆：視圖中同樓層、非帷幕牆；Type 名（移除 `__WallCut__WallCustom_xxx` 後綴後）含 `includeTypeKeywords`（預設「隔間」）；`newOnly` 時建立階段＝視圖階段；`restrictToApplicationRooms` 時牆中點兩側（半牆厚＋0.15m）任一點落在 `室裝申請範圍`=Yes 的 Room。
- 長度＝Location Curve（牆心）m 取 2 位；高度＝Unconnected Height。
- 計算式：同 Type 依高度分列 `(a+b+…)*h=A㎡*2=B㎡`（雙面）；`singleSidedKeywords`（單面／面層／吸音）不乘 2；每 Type `合計：`。說明＝Wall Type Description，空白時用 Type 名。
- 尺寸：每道直牆沿牆心畫 `<Invisible lines>` 參照線（Comments 標記 `室裝_隔間牆尺寸`），以其兩端點 Reference 建 Dimension（值＝牆心長度）；重跑先刪標記線，尺寸隨之刪除。弧牆僅計算不標註。
- 計算式 Text Note 包成 Group `<樓層>_隔間牆數量計算`。

## 4e. 門窗標籤與簡表（tag_doors_windows_in_view、create_door_window_brief_schedules，未在 Revit 實測）

- 標籤：視圖中門窗，預設只標 From/To Room（視圖階段）為申請範圍者、略過已標；Tag 類型預設為該 Tag 類別的預設類型；位置在門窗中心沿 Facing 反向偏移半牆厚＋`offsetMm`。回報 Type Mark 空白或非 `D/W/DW+數字` 者。
- 簡表：依樓層實際出現的 Type Mark 前綴（最長前綴優先，DW 先於 D）建 Schedule：欄位 Type Mark（`編號`）、Description（`說明`）、Level（隱藏，篩選本層）；篩選 BeginsWith 前綴，D 另加 NotBeginsWith DW；不逐項、依編號排序；階段＝`phaseName`。回報缺說明的類型。

## 4f. 裝修範圍、隔間牆圖例（create_scope_wall_legend，未在 Revit 實測）

- 列：`室裝_申請範圍` → `室裝_非申請範圍` → 原有牆 → 新設牆（平面視圖中使用、Type 名含「隔間」；建立階段＝視圖階段為新設）。
- 範圍圖塊＝Filled Region；牆圖塊＝複製專案中任一 Legend Component 後改 `LEGEND_COMPONENT` 為該 Wall Type、視圖方向設平面、長度＝圖塊寬（填充樣式沿用 Wall Type 設定，不另建）。
- Revit API 無法憑空建 Legend：複製元素最少的既有 Legend（或 `seedLegendName`）後清空；同名已存在時清空重畫。
- 版面：圖例欄 30mm、說明欄 110mm、列高 12mm（紙面），表頭 `圖例｜說　明`。

## 3b. 裝修範圍 Filled Region 邊界失敗備援（create_room_filled_regions）

依序嘗試：原邊界 → 清理極短邊（<5mm）與共線點 → 每圈往內縮 2mm（分開互相接觸的內外圈）→ Finish 邊界；使用的備援列在 `Fallbacks`。

圖樣：`fillPatternName` 只在 Type 不存在、需新建時生效（找不到名稱會退回實心）。Type 已存在要換圖樣：
1. `list_fill_patterns`（唯讀，`target:"Drafting"`、可加 `nameContains`）列出 Id、名稱、各組線角度與間距 mm
2. `modify_element_parameter`：Type 的 `Foreground Fill Pattern` = 圖樣 Id（所有使用該 Type 的區域與圖例同步）

非申請範圍斜線建議線距約 2mm；內建 `Diagonal up` 線距僅約 0.3mm，出圖呈灰塊。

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
