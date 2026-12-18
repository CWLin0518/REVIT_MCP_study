---
name: wall-check
description: "牆壁檢查機制：偵測 Revit 牆壁的 Exterior/Interior 面方向是否正確，避免飾面錯位、容積計算邊界判斷錯誤。當使用者提到牆壁內外方向、wall orientation、wall check、Exterior Side、Interior Side 時觸發。亦涵蓋完成面牆依宿主開口分段留空與 Join Geometry。"
metadata:
  version: "1.2"
  updated: "2026-12-02"
  created: "2025-12-14"
  contributors:
    - "shuotao"
  references: []  # TODO: 月小聚補法規條號或外部依據
  related: []  # TODO: 月小聚補相關 domain（檔名）
  referenced_by:
    - element-query
    - wall-orientation-check
    - revit-finish-wall-openings
  tags: [牆壁, wall, 內外方向, orientation, Exterior Side, Interior Side, wall check]
---

# 牆壁檢查機制

## 問題背景

建模者可能因不熟悉 Revit，導致牆壁的內外方向顛倒。這會影響：
1. 牆的 Exterior Side / Interior Side 標記錯誤
2. 牆飾面可能貼在錯誤的一側
3. 容積計算時邊界判斷錯誤

## 檢查流程

```
Step 1: classify_walls(level)
        → 區分內牆與外牆

Step 2: check_wall_orientation(wall_ids)
        → 檢查外牆內外側方向
        → 回傳：正確 / 可能錯誤 / 不確定

Step 3: highlight_walls_by_status(結果)
        → 視圖中顯示顏色標記
        → 綠色：方向正確
        → 紅色：方向可能錯誤
        → 黃色：需要人工確認
        → 藍色：內牆
```

## 判斷邏輯

### 區分內外牆
- 檢查牆的 Function 參數
- 檢查牆是否接觸建築外皮
- 檢查牆的類型名稱

### 判斷外牆方向
- 射線檢測：從 Exterior 側發射射線，檢查是否碰到其他元素
- 房間檢測：Exterior 側不應該有房間
- Bounding Box：外牆的 Exterior 側應該朝向建築外部

## 完成面牆留空及幾何接合

以原牆的牆面與標高為範圍。接合後，各牆段保留獨立的 Revit 元素 ID。

### 宿主與開口判定

1. Read the active document, view, and selection. For each finish wall, record its ID, type ID, actual solid extents and thickness, location line, level and base elevation, height, phase, design option, workset, and room-bounding setting. Check hosted elements and other deletion dependencies.
2. Find the supporting wall and side by matching the finish's back face to the actual host face over the selected span and height. Compare face planes, normals, overlap, and phases. Nearby walls and matching centerlines are candidate evidence. Ask for the intended host if multiple faces still fit. Check linked-model transforms when applicable.
3. Use host inserts and actual face/solid cut geometry to verify the aperture. A door's bounding box can include its swing, and window bounds can include trim. Use verified jamb, sill, and head edges projected onto the finish plane. The live `create_wall_face_finish` dry run can supply `Openings` and the host-face origin and direction can be established from the plan and geometry. Inspect the openings even if the trial stops on an overlap with the original finish. Compute elevations from the host base, then convert to the finish's elevation system.
4. Clip each projected opening to the original finish footprint and height. Leave a finish alone if no verified opening intersects it. Flag ambiguous apertures or unsupported wall geometry before changing that finish.

### 分段、接合及驗證

1. Subtract the union of clipped apertures from the finish elevation outline. For straight vertical walls with rectangular cuts, split at the opening bottom and top elevations, subtract the opening intervals within each band, and merge vertically adjacent intervals with matching ends. A single internal opening usually leaves a bottom, a top, and two jamb pieces. Full-height or edge-touching openings may yield fewer pieces or disconnected regions. Keep the cut clear and respect Revit's minimum wall length.
2. Preserve the selected finish's plane, original endpoints, thickness, material/type, level, extent, phase, workset and room-bounding setting. Validate the tool's capabilities before editing. Before editing, record the original and planned wall geometry and parameters, validate deletion dependencies, and establish a recovery path. Execute in this order: delete only the verified original finish, create the planned pieces, join them, then verify. Prefer one transaction group that rolls back the deletion as well as the new geometry if any operation or verification fails. Use `create_wall_face_finish` replacement mode only if the loaded version supports the requested bounds, replacement, and joining. Legacy full-host creation can extend outside the selected span.
3. With individual calls, `create_wall` takes XY and height in mm. Read back the actual type and level immediately, since the loaded implementation may use project defaults. Use `change_element_type` and `modify_element_parameter` when needed. `modify_element_parameter` takes length doubles in internal feet (mm divided by 304.8). Read back the resulting base elevation and height. Keep track of every new ID. If a call times out, query the target geometry and reconcile the change before retrying. With separate calls, establish an available Undo path before deleting the source. Verify deletion, then create the planned pieces. If a step fails after deletion, reverse the run through Undo where available, including restoring the original wall and its dependencies. Verify recovery and explicitly report any state that could not be restored.
4. Apply Revit **Join Geometry** to new pieces that share a face with nonzero area. Example for one interior opening: join the bottom and top pieces to each jamb piece. Use `join_geometry` (explicit `{ elementIdA, elementIdB }` pairs; `dryRun` defaults to true and rolls back, set `dryRun=false` to apply; it reports AlreadyJoined, Rejected, Failed and verifies each pair with `AreElementsJoined` after commit, rolling the whole group back on any failure), or Revit's Modify > Geometry > Join command in an elevation or 3D view where the pieces can be selected reliably. In a project transaction, `JoinGeometryUtils.AreElementsJoined` guards `JoinGeometryUtils.JoinGeometry` and verifies each pair. Wall end joins, `join_wall_tops`, and restoration of previously removed joins serve different operations. Inspect the loaded tools before changing the model. If Join Geometry and its verification are unavailable, report the missing capability and avoid leaving an unverified replacement.
5. Verify the opening widths, sill/head elevations, overall outline, all requested joins, and seams in a suitable view or via Revit geometry. Verify that the host, door and window instances, and adjacent walls are intact. Check that each connected region has the intended joins and that no wall crosses an aperture. If a step fails, use the recovery path established before deleting the source.

Report the original and new finish IDs, corresponding hosts and opening dimensions, and the Join Geometry result. Identify skipped walls and remaining unverified work explicitly.

[Autodesk Revit Join Geometry](https://help.autodesk.com/cloudhelp/2025/ENU/Revit-Model/files/GUID-F3D6884F-F1E3-471B-81FB-ECE93D9C2671.htm)
