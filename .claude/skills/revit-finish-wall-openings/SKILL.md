---
name: revit-finish-wall-openings
description: "依宿主牆實際門窗開口分段重建 Revit 完成面牆，並幾何接合新牆段。適用於選取既有磁磚牆或完成面牆後要求門窗留空、分段建牆、finish wall openings 或 Join Geometry。"
---

# 完成面牆分段留空與幾何接合

## Workflow

1. 讀取目前視圖與所選完成面牆。逐牆確認宿主、貼附側、原牆範圍與實際開口。沒有相交開口的牆保留原樣。
2. 把確認的開口投影到完成面牆，先算出每段新牆的端點、底標高、高度、類型及接合配對。確認原牆範圍、刪除相依性與復原方式後，先刪除原牆，再依計畫建立原生牆段。建模與失敗處理依下方 SOP。
3. 對共面的相鄰新牆段以 `join_geometry` 執行 Join Geometry（先 dry run 再套用）。以實際接合關係和牆段幾何核對接縫與開口。完成替換後回報原牆、新牆段、宿主與開口尺寸，以及接合結果。

## 工具

| 工具 | 用途 |
|---|---|
| `get_active_view`、`get_selected_elements` | 確認視圖與選取範圍 |
| `get_wall_info`、`get_element_info`、`get_element_geometry`、`query_walls_by_location` | 查核原牆、候選宿主與門窗 |
| `create_wall_face_finish` | 以 dry run 擷取宿主面開口證據，先查明實際載入版本的能力 |
| `delete_element` | 新牆配置及復原方式確認後，移除指定的原完成面牆 |
| `create_wall`、`change_element_type`、`modify_element_parameter` | 個別建立與調整原生牆段 |
| `join_geometry`（先 dryRun，再 `dryRun=false`；逐對回報 Status） | 接合共用實體面的牆段並查核接合關係 |

## Reference

[牆壁檢查 SOP 的完成面牆留空及幾何接合](../../../domain/wall-check.md#完成面牆留空及幾何接合)
