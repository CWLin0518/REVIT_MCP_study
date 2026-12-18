/**
 * 牆/門窗/結構工具 — architect, structural Profile
 */

import { Tool } from "@modelcontextprotocol/sdk/types.js";

export const wallTools: Tool[] = [
    {
        name: "create_wall",
        description: "在 Revit 中建立一面牆。需要指定起點、終點座標和高度。",
        inputSchema: {
            type: "object",
            properties: {
                startX: { type: "number", description: "起點 X 座標（公釐）" },
                startY: { type: "number", description: "起點 Y 座標（公釐）" },
                endX: { type: "number", description: "終點 X 座標（公釐）" },
                endY: { type: "number", description: "終點 Y 座標（公釐）" },
                height: { type: "number", description: "牆高度（公釐）", default: 3000 },
                wallType: { type: "string", description: "牆類型名稱（選填）" },
            },
            required: ["startX", "startY", "endX", "endY"],
        },
    },
    {
        name: "create_floor",
        description: "在 Revit 中建立樓板。需要指定邊界點座標。",
        inputSchema: {
            type: "object",
            properties: {
                points: { type: "array", description: "樓板邊界點陣列", items: { type: "object", properties: { x: { type: "number" }, y: { type: "number" } } } },
                levelName: { type: "string", description: "樓層名稱", default: "Level 1" },
                floorType: { type: "string", description: "樓板類型名稱（選填）" },
            },
            required: ["points"],
        },
    },
    {
        name: "create_door",
        description: "在指定的牆上建立門。可指定 sourceElementId 來複製現有門的類型、instance 參數與 facing/hand 朝向。",
        inputSchema: {
            type: "object",
            properties: {
                wallId: { type: "number", description: "要放置門的牆 ID" },
                locationX: { type: "number", description: "門在牆上的位置 X 座標（公釐）" },
                locationY: { type: "number", description: "門在牆上的位置 Y 座標（公釐）" },
                doorType: { type: "string", description: "門類型名稱（選填）" },
                sourceElementId: { type: "number", description: "來源門 ID（選填，用於複製其類型、參數與朝向）" },
            },
            required: ["wallId", "locationX", "locationY"],
        },
    },
    {
        name: "create_window",
        description: "在指定的牆上建立窗。可指定 sourceElementId 來複製現有窗的類型、instance 參數與 facing/hand 朝向。",
        inputSchema: {
            type: "object",
            properties: {
                wallId: { type: "number", description: "要放置窗的牆 ID" },
                locationX: { type: "number", description: "窗在牆上的位置 X 座標（公釐）" },
                locationY: { type: "number", description: "窗在牆上的位置 Y 座標（公釐）" },
                windowType: { type: "string", description: "窗類型名稱（選填）" },
                sourceElementId: { type: "number", description: "來源窗 ID（選填，用於複製其類型、參數與朝向）" },
            },
            required: ["wallId", "locationX", "locationY"],
        },
    },
    {
        name: "get_wall_info",
        description: "取得牆的詳細資訊，包含厚度、長度、高度、位置線座標等。",
        inputSchema: {
            type: "object",
            properties: { wallId: { type: "number", description: "牆的 Element ID" } },
            required: ["wallId"],
        },
    },
    {
        name: "create_dimension",
        description: "在指定視圖中建立尺寸標註。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "要建立標註的視圖 ID" },
                startX: { type: "number", description: "起點 X 座標（公釐）" },
                startY: { type: "number", description: "起點 Y 座標（公釐）" },
                endX: { type: "number", description: "終點 X 座標（公釐）" },
                endY: { type: "number", description: "終點 Y 座標（公釐）" },
                offset: { type: "number", description: "標註線偏移距離（公釐）", default: 500 },
            },
            required: ["viewId", "startX", "startY", "endX", "endY"],
        },
    },
    {
        name: "create_corridor_dimension",
        description: "走廊寬度標註 — 自動偵測房間邊界的平行牆對，建立精確的牆到牆尺寸標註。回傳每個區段的實測寬度與合規判定。",
        inputSchema: {
            type: "object",
            properties: {
                roomId: { type: "number", description: "走廊房間的 Element ID" },
                viewId: { type: "number", description: "要建立標註的平面視圖 ID" },
            },
            required: ["roomId", "viewId"],
        },
    },
    {
        name: "query_walls_by_location",
        description: "查詢指定座標附近的牆體，回傳牆厚度、位置線與牆面座標。",
        inputSchema: {
            type: "object",
            properties: {
                x: { type: "number", description: "搜尋中心 X 座標" },
                y: { type: "number", description: "搜尋中心 Y 座標" },
                searchRadius: { type: "number", description: "搜尋半徑 (mm)" },
                level: { type: "string", description: "樓層名稱 (選填)" },
            },
            required: ["x", "y", "searchRadius"],
        },
    },
    {
        name: "unjoin_wall_joins",
        description: "取消牆體與柱子等元素的幾何接合關係。常用於元素上色前的前置作業。",
        inputSchema: {
            type: "object",
            properties: {
                wallIds: { type: "array", items: { type: "number" }, description: "要取消接合的牆體 Element ID 列表" },
                viewId: { type: "number", description: "視圖 ID" },
            },
        },
    },
    {
        name: "rejoin_wall_joins",
        description: "恢復先前由 unjoin_wall_joins / unjoin_column_joins / unjoin_element_joins 取消的接合關係（共用 pair 儲存，限同一 Revit session）。",
        inputSchema: { type: "object", properties: {} },
    },
    {
        name: "unjoin_column_joins",
        description: "以柱子為中心解除其與鄰近元素的幾何接合，涵蓋牆、樓板、結構樑。未指定 columnIds 時預設整個專案所有柱（或 viewId 內的柱）。可用 rejoin_wall_joins 還原（限同一 Revit session）。",
        inputSchema: {
            type: "object",
            properties: {
                columnIds: { type: "array", items: { type: "number" }, description: "要處理的柱子 Element ID 列表（選填，預設為全部柱）" },
                viewId: { type: "number", description: "視圖 ID（選填，未給 columnIds 時用來限縮範圍）" },
            },
        },
    },
    {
        name: "unjoin_element_joins",
        description: "通用版：以任一類別為中心解除其與指定 target 類別的幾何接合。預設 target 為 8 類（Walls、Floors、Columns、StructuralColumns、StructuralFraming、StructuralFoundation、Roofs、Ceilings）。共用 _unjoinedPairs，可用 rejoin_wall_joins 還原（限同一 Revit session）。",
        inputSchema: {
            type: "object",
            properties: {
                sourceCategory: { type: "string", description: "來源類別名稱（不含 OST_ 前綴，例如 StructuralFraming、Walls、Floors）" },
                targetCategories: {
                    type: "array",
                    items: { type: "string" },
                    description: "目標類別名稱陣列（選填，預設 8 類：Walls、Floors、Columns、StructuralColumns、StructuralFraming、StructuralFoundation、Roofs、Ceilings）",
                },
                elementIds: { type: "array", items: { type: "number" }, description: "要處理的來源 Element ID 列表（選填，預設為該類別全部）" },
                viewId: { type: "number", description: "視圖 ID（選填，未給 elementIds 時用來限縮範圍）" },
            },
            required: ["sourceCategory"],
        },
    },
    {
        name: "join_wall_tops",
        description: "將指定樓層的牆，其頂部與上方的樓板、天花板、結構樑做幾何接合 (JoinGeometry)。回傳成功接合/已接合跳過/失敗的統計與各樓層明細。常用於樓層牆體建模後的批次頂接合。",
        inputSchema: {
            type: "object",
            properties: {
                levels: {
                    type: "array",
                    items: { type: "string" },
                    description: "要處理的樓層名稱列表，例如 [\"2F\", \"3F\"]。省略或空陣列代表處理全部樓層。",
                },
            },
        },
    },
    {
        name: "join_geometry",
        description: "對明確指定的元素配對執行 Join Geometry。預設 dryRun=true：實際接合並提交驗證後整組回滾。冪等（已接合者回報 AlreadyJoined 不重做）；無效配對（相同元素、重複、不存在、類型、群組內、他人持有、外框不相接）會拒絕整批且不改模型。提交後以 AreElementsJoined 逐對驗證，任何失敗整組回滾。回傳每對 Status（WouldJoin/Joined/AlreadyJoined/Rejected/Failed/NotApplied）與原因。",
        inputSchema: {
            type: "object",
            properties: {
                pairs: {
                    type: "array",
                    maxItems: 500,
                    description: "要接合的元素配對（最多 500 對）",
                    items: {
                        type: "object",
                        properties: {
                            elementIdA: { type: "number", description: "第一個元素的 Element ID" },
                            elementIdB: { type: "number", description: "第二個元素的 Element ID" },
                        },
                        required: ["elementIdA", "elementIdB"],
                    },
                },
                dryRun: { type: "boolean", description: "預設 true：試算後回滾；設 false 才實際套用" },
            },
            required: ["pairs"],
        },
    },
    {
        name: "set_wall_location_lines",
        description: "批次修改直牆定位線的起訖點（公釐），可同時調整牆的位置與長度。全部成功才提交，預設 dryRun 試算後回滾；保留 Z 與牆方向，拒絕釘選、群組內、弧形牆及超過 maxShiftMm 的位移。",
        inputSchema: {
            type: "object",
            properties: {
                walls: {
                    type: "array",
                    description: "要修改的牆與新定位線",
                    items: {
                        type: "object",
                        properties: {
                            wallId: { type: "number", description: "牆的 Element ID" },
                            startX: { type: "number", description: "新起點 X（公釐）" },
                            startY: { type: "number", description: "新起點 Y（公釐）" },
                            endX: { type: "number", description: "新終點 X（公釐）" },
                            endY: { type: "number", description: "新終點 Y（公釐）" },
                        },
                        required: ["wallId", "startX", "startY", "endX", "endY"],
                    },
                },
                dryRun: { type: "boolean", description: "true 時試算後回滾，不改模型", default: true },
                maxShiftMm: { type: "number", description: "單一端點允許的最大位移（公釐）", default: 150 },
                resolveJoinFailures: {
                    type: "boolean",
                    description: "true 時，清單內的牆若發生「無法維持接合」，自動取消該組接合",
                    default: false,
                },
                detachTopAttachments: {
                    type: "array",
                    description: "移牆前解除清單內牆的牆頂附著；解除後牆頂高度若改變則整批回滾",
                    items: {
                        type: "object",
                        properties: {
                            wallId: { type: "number", description: "牆的 Element ID（必須也在 walls 內）" },
                            targetIds: { type: "array", items: { type: "number" }, description: "附著目標（樓板等）的 Element ID" },
                        },
                        required: ["wallId", "targetIds"],
                    },
                },
                rebuildSketchEdges: {
                    type: "array",
                    description: "移牆前，把天花板草圖中位於指定軸線上的直線原位重建，以解除與牆的關聯",
                    items: {
                        type: "object",
                        properties: {
                            elementId: { type: "number", description: "天花板 Element ID" },
                            axis: { type: "string", enum: ["x", "y"], description: "邊線所在的固定座標軸" },
                            valueMm: { type: "number", description: "該軸的座標值（公釐）" },
                        },
                        required: ["elementId", "axis", "valueMm"],
                    },
                },
            },
            required: ["walls"],
        },
    },
    {
        name: "set_wall_type_cut_patterns",
        description: "為指定樓層平面視圖中、建立階段（Phase Created）完全相符的基本牆，每個來源牆類型配一個固定且彼此不同、出圖可讀的製圖（Drafting）剖切前景填充。只改主體層材質：結構層優先，其次核心邊界內各層，再其次最厚層；複製來源材質（含 <依品類> 解析為牆品類材質）保留外觀與其他設定，只改剖切前景圖案與顏色，實心剖切背景會清除。類型若被範圍外的實例使用（全文件檢查）則複製為「{類型}__WallCut」並只改目標牆。群組內需換類型的牆、疊層牆成員、他人借出元素、名稱衝突皆列為阻擋，整批不改；執行在單一 Transaction 內，任何錯誤全部回滾。重跑時已處理的類型不會重複建立。預設 dryRun。patternMode=GraySolid 時改為：範圍為建立階段有效且「不等於」phaseName 的基本牆（建立階段未知/無效的牆不處理，列於 InvalidPhaseWalls）；所有非薄膜且有厚度的層改用「{來源材質}__WallGray」複本，剖切前景＝內建實心填滿、RGB 160 灰，清除剖切背景；目標類型的粗略填充圖案/顏色同樣設為實心填滿 RGB 160（粗略視圖可見）；隔離複本命名「{類型}__WallGray」；內建實心填滿不會被修改；提交後逐牆回讀驗證。patternMode=Custom（通用「編輯類型 > 結構 > 材料 > 圖形 > 剖切圖案」）：範圍＝viewIds 各樓層平面中可見基本牆、wallIds 指定牆、wallTypeIds 指定基本牆類型的全部實例（無實例也直接改類型）三者聯集，再套用選填的 phaseName（建立階段完全相符）與 typeNames/typeNameRegex 類型篩選；層選擇 layers=Structure/Core/Primary/All 或 layerIndices（0 起算）；cutForeground/cutBackground 各自 set（製圖填充名稱完全相符、patternId 或 solidFill 內建實心填滿，選填 RGB）/preserve/clear，名稱不存在或重名即阻擋。已符合的層不動；其餘複製材質為「{來源材質}__WallCustom_{雜湊}」只改指定通道；共用類型複製為「{類型}__WallCustom_{雜湊}」只換目標牆；不建立或修改任何填充圖案；交易提交前後皆回讀驗證，任何差異整批回滾；相同請求重跑為 AlreadyApplied。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "integer", minimum: 1, description: "樓層平面視圖 Element ID。Hatch/GraySolid/Concrete 必填（不使用目前視圖）；Custom 時視同 viewIds 的一員" },
                phaseName: { type: "string", minLength: 1, description: "建立階段名稱，須與 Phase 名稱完全相同（區分大小寫）。Hatch/Concrete：處理等於此階段的牆；GraySolid：處理有效且不等於此階段的牆（以上三模式必填）；Custom：選填，只處理建立階段等於此階段的牆" },
                patternMode: { type: "string", enum: ["Hatch", "GraySolid", "Concrete", "Custom"], default: "Hatch", description: "Hatch：每類型不同「型式」製圖填充（線角度＋實線/虛線；只差間距的變體視為同型式，不會配給不同類型）；GraySolid：其他階段牆使用灰色實心；Concrete：指定建立階段的 RC 牆使用混凝土剖面填充；Custom：自訂剖切前景/背景圖案與顏色。" },
                viewIds: { type: "array", items: { type: "integer", minimum: 1 }, description: "Custom：一或多個樓層平面視圖 ID，範圍為各視圖可見基本牆的聯集" },
                wallIds: { type: "array", items: { type: "integer", minimum: 1 }, description: "Custom：明確指定的基本牆實例 ID（非基本牆即阻擋）" },
                wallTypeIds: { type: "array", items: { type: "integer", minimum: 1 }, description: "Custom：基本牆類型 ID；範圍為該類型在全文件的所有實例。所有實例都在範圍內（含零實例）時直接修改類型本身" },
                typeNames: { type: "array", items: { type: "string", minLength: 1 }, description: "Custom：選填，只處理類型名稱完全相符者（區分大小寫）" },
                typeNameRegex: { type: "string", minLength: 1, description: "Custom：選填，類型名稱須符合此正規表示式" },
                layers: { type: "string", enum: ["Structure", "Core", "Primary", "All"], description: "Custom：層選擇（與 layerIndices 擇一，預設 Primary）。Structure＝結構功能層；Core＝核心邊界內；Primary＝結構→核心→最厚（同 Hatch）；All＝所有非薄膜有厚度層。皆排除薄膜與零厚度層，不回退；無符合層即阻擋" },
                layerIndices: { type: "array", items: { type: "integer", minimum: 0 }, minItems: 1, description: "Custom：明確 0 起算層索引（由外而內，同編輯部件對話框）；任一類型不存在該索引即阻擋" },
                cutForeground: {
                    type: "object",
                    description: "Custom：剖切前景。action=set 時給 patternName（製圖填充名稱完全相符）/patternId/solidFill 擇一，及/或 color；preserve 保留；clear 清除圖案。省略＝preserve",
                    properties: {
                        action: { type: "string", enum: ["set", "preserve", "clear"] },
                        patternName: { type: "string", minLength: 1 },
                        patternId: { type: "integer", minimum: 1 },
                        solidFill: { type: "boolean", description: "使用內建實心填滿（只引用，不修改）" },
                        color: { type: "array", items: { type: "integer", minimum: 0, maximum: 255 }, minItems: 3, maxItems: 3, description: "[R,G,B]；省略則保留原顏色" },
                    },
                    required: ["action"],
                },
                cutBackground: {
                    type: "object",
                    description: "Custom：剖切背景，格式同 cutForeground。省略＝preserve",
                    properties: {
                        action: { type: "string", enum: ["set", "preserve", "clear"] },
                        patternName: { type: "string", minLength: 1 },
                        patternId: { type: "integer", minimum: 1 },
                        solidFill: { type: "boolean" },
                        color: { type: "array", items: { type: "integer", minimum: 0, maximum: 255 }, minItems: 3, maxItems: 3 },
                    },
                    required: ["action"],
                },
                copyCutForegroundToSurface: { type: "boolean", description: "Custom：把各層材料設定後的剖切前景圖案和顏色複製到表面前景。剖切前景無圖案時清除表面前景。預設 false" },
                clearSurfaceBackground: { type: "boolean", description: "Custom：清除各層材料的表面背景圖案。預設 false" },
                dryRun: { type: "boolean", description: "true 時只回報計畫、對應與阻擋，不改模型", default: true },
            },
        },
    },
    {
        name: "create_wall_face_finish",
        description: "沿直線、垂直基本牆的實際側面建立獨立單層覆層牆。可指定牆 ID 或使用目前選取，指定內側、外側或雙面以及從宿主牆底起算的高度。矩形門窗開口和可驗證的鄰牆交疊會從覆層範圍扣除，必要時分成多段並保留低隔板上方的覆層。覆層沿用宿主樓層、階段與作用中設計選項，非結構、不作為房間邊界。無法確認的輪廓或重疊會阻擋整批，完全符合的既有覆層會略過。預設提交試建交易、回讀驗證並回滾整個交易群組，正式執行也會在驗證通過後才保留。",
        inputSchema: {
            type: "object",
            properties: {
                wallIds: { type: "array", items: { type: "integer", minimum: 1 }, minItems: 1, description: "宿主牆 Element ID 列表（選填；省略時使用目前選取）" },
                replaceFinishWallIds: { type: "array", items: { type: "integer", minimum: 1 }, minItems: 1, description: "Existing finish wall IDs in host wallIds order. Confines each replacement to its original span and replaces it atomically." },
                finishWallTypeId: { type: "integer", minimum: 1, description: "粉刷牆類型 ID，須為單層基本牆類型（可由 get_wall_types 取得）" },
                side: { type: "string", enum: ["exterior", "interior", "both"], description: "要粉刷的宿主側面：exterior / interior / both" },
                heightMm: { type: "number", exclusiveMinimum: 0, description: "粉刷牆高度（公釐），從宿主牆底起算，不可超過宿主側面高度" },
                dryRun: { type: "boolean", description: "true 時完整試建並驗證後回滾，不改模型", default: true },
            },
            required: ["finishWallTypeId", "side", "heightMm"],
        },
    },
    {
        name: "get_all_grids",
        description: "取得專案中所有網格線（Grid）的資訊。",
        inputSchema: { type: "object", properties: {} },
    },
    {
        name: "get_column_types",
        description: "取得專案中所有可用的柱類型。",
        inputSchema: {
            type: "object",
            properties: { material: { type: "string", description: "篩選材質（選填）" } },
        },
    },
    {
        name: "create_column",
        description: "在指定位置建立柱子。",
        inputSchema: {
            type: "object",
            properties: {
                x: { type: "number", description: "X 座標（公釐）" },
                y: { type: "number", description: "Y 座標（公釐）" },
                bottomLevel: { type: "string", description: "底部樓層名稱", default: "Level 1" },
                topLevel: { type: "string", description: "頂部樓層名稱（選填）" },
                columnType: { type: "string", description: "柱類型名稱（選填）" },
            },
            required: ["x", "y"],
        },
    },
    {
        name: "get_furniture_types",
        description: "取得專案中已載入的家具類型清單。",
        inputSchema: {
            type: "object",
            properties: { category: { type: "string", description: "家具類別篩選（選填）" } },
        },
    },
    {
        name: "place_furniture",
        description: "在指定位置放置家具實例。",
        inputSchema: {
            type: "object",
            properties: {
                x: { type: "number", description: "X 座標（公釐）" },
                y: { type: "number", description: "Y 座標（公釐）" },
                furnitureType: { type: "string", description: "家具類型名稱" },
                level: { type: "string", description: "樓層名稱", default: "Level 1" },
                rotation: { type: "number", description: "旋轉角度（度）", default: 0 },
            },
            required: ["x", "y", "furnitureType"],
        },
    },
    {
        name: "get_wall_types",
        description: "取得專案中所有可用的牆類型，包含名稱和 Element ID。",
        inputSchema: {
            type: "object",
            properties: {
                search: { type: "string", description: "關鍵字篩選（選填）" },
            },
        },
    },
    {
        name: "change_element_type",
        description: "變更 Revit 元素的類型（例如將牆從 Type A 改為 Type B）。",
        inputSchema: {
            type: "object",
            properties: {
                elementId: { type: "number", description: "元素 ID" },
                elementIds: { type: "array", items: { type: "number" }, description: "元素 ID 列表（用於批量變更）" },
                typeId: { type: "number", description: "目標類型的 Element ID" },
            },
            required: ["typeId"],
        },
    },
    {
        name: "get_line_styles",
        description: "取得目前專案中可用的線型 (GraphicsStyles)，例如：虛線、細線等。",
        inputSchema: { type: "object", properties: {} },
    },
    {
        name: "trace_stair_geometry",
        description: "自動分析視圖中的樓梯幾何，偵測被牆、版等物件遮擋的邊緣線段，回傳座標以供後續繪製虛線。",
        inputSchema: { type: "object", properties: {} },
    },
];
