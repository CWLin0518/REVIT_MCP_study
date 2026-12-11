import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * 室內裝修審查圖說工具 — architect, fire-safety Profile
 * C# handlers: CommandExecutor.InteriorReview.cs（命令）+ CommandExecutor.InteriorReviewGeometry.cs（分割幾何）
 * Domain SOP: domain/interior-review-drawings.md
 *
 * 單位慣例：座標輸入/輸出 mm；計算式 m、固定 2 位小數、乘號 `*`；面積計算圖邊長 cm；判定 `.....OK`。
 * 通用文字標註請用既有 create_text_note（已擴充 textNoteTypeName / rotationDeg / horizontalAlignment）。
 */

const sweepAngleProp = {
    type: "number",
    description: "選填：強制分割掃描方向（度）。未給則自動依主要邊方向嘗試多個角度，取塊數最少者。",
};

const textTypeProps = {
    textNoteTypeName: { type: "string", description: "計算式／檢討文字的 TextNoteType 名稱（完全相符優先，其次包含）。未給用專案預設文字類型。" },
    textNoteTypeId: { type: "number", description: "計算式／檢討文字的 TextNoteType ElementId（優先於名稱）。" },
    textX: { type: "number", description: "計算式／檢討文字左上角 X（mm，視圖座標）。未給則放在圖形右側。" },
    textY: { type: "number", description: "計算式／檢討文字左上角 Y（mm）。未給則與圖形頂端齊。" },
};

export const interiorReviewTools: Tool[] = [
    {
        name: "get_room_area_decomposition",
        title: "Room 牆心邊界面積分割（矩形/三角形/梯形/扇形）",
        description:
            "Read rooms' wall-centre boundaries (SpatialElementBoundaryOptions = Center by default) and split each polygon into rectangles / triangles / trapezoids, arcs into sectors (π*r*r*θ/360) or segments. " +
            "Returns per piece: vertices (mm), dimensions (m, 2 decimals), area (㎡, computed from the rounded dimensions so the formula checks on a calculator), and a formula line like `1. 12.00*8.50=102.00`. " +
            "Read-only. Used for 室裝審查 A2 面積計算 / A1 申請面積. See domain/interior-review-drawings.md.",
        inputSchema: {
            type: "object",
            properties: {
                roomIds: { type: "array", items: { type: "number" }, description: "Room ElementId 清單。與 levelName 擇一。" },
                levelName: { type: "string", description: "樓層名稱；取該層所有已放置房間（依房號排序）。" },
                boundaryLocation: {
                    type: "string",
                    enum: ["Center", "Finish", "CoreCenter", "CoreBoundary"],
                    description: "邊界位置，預設 Center（牆心，室裝面積計算規則）。",
                },
                sweepAngleDeg: sweepAngleProp,
                startNumber: { type: "number", description: "分割塊起始編號，預設 1（跨房間連續編號）。" },
            },
        },
    },
    {
        name: "get_ceiling_boundaries",
        title: "讀取天花板邊界並依 Ceiling Type 分組計算",
        description:
            "Read Ceiling element boundaries (Ceiling.SketchId sketch profile, Revit 2022+; falls back to the bottom face edges) and optionally split them into rectangles / triangles / trapezoids / sectors. " +
            "Results are grouped by Ceiling Type with per-type totals and formula lines (`合計：xx.xx㎡`) for 室裝審查 A3 天花材料數量計算. Read-only.",
        inputSchema: {
            type: "object",
            properties: {
                ceilingIds: { type: "array", items: { type: "number" }, description: "Ceiling ElementId 清單。" },
                levelName: { type: "string", description: "樓層名稱（取該層所有天花板）。" },
                viewId: { type: "number", description: "只取此視圖中可見的天花板（可與 levelName 併用）。" },
                includeDecomposition: { type: "boolean", description: "是否回傳分割塊與計算式，預設 true。" },
                sweepAngleDeg: sweepAngleProp,
                startNumber: { type: "number", description: "分割塊起始編號，預設 1。" },
            },
        },
    },
    {
        name: "create_area_calculation_drafting_view",
        title: "建立面積計算圖 Drafting View（單線圖＋編號＋計算式）",
        description:
            "Create a Drafting View area-calculation drawing (室裝審查 A2 面積計算 / A3 天花材料數量計算): single-line boundary + split lines (Detail Lines), a circled number ①② at each piece centre (Text Note, or a Generic Annotation family if given), " +
            "edge lengths in cm as rotated Text Notes, and one calculation Text Note: title, `1. 12.00*8.50=102.00` …, `申請面積合計：xxx.xx ㎡` (rooms) or per Ceiling Type `<Type> 面積計算：` … `合計：xx.xx㎡`. " +
            "Use dryRun=true to preview the formula text without touching the model.",
        inputSchema: {
            type: "object",
            properties: {
                source: { type: "string", enum: ["room", "ceiling"], description: "來源：room（Room 牆心邊界，預設）或 ceiling（Ceiling 邊界，依 Type 分組）。" },
                elementIds: { type: "array", items: { type: "number" }, description: "Room 或 Ceiling ElementId 清單。與 levelName 擇一。" },
                levelName: { type: "string", description: "樓層名稱（取該層全部 Room／Ceiling）。" },
                boundaryLocation: { type: "string", enum: ["Center", "Finish", "CoreCenter", "CoreBoundary"], description: "Room 邊界位置，預設 Center。" },
                sweepAngleDeg: sweepAngleProp,
                startNumber: { type: "number", description: "起始編號，預設 1。" },
                viewName: { type: "string", description: "Drafting View 名稱，預設 `<樓層>_面積計算` 或 `<樓層>_天花材料數量計算`。" },
                existingViewPolicy: { type: "string", enum: ["suffix", "reuse", "error"], description: "同名視圖已存在時：suffix（另建 _2，預設）、reuse（畫進既有視圖）、error。" },
                scale: { type: "number", description: "新視圖比例（100 = 1:100），預設 100。" },
                title: { type: "string", description: "計算式標題。預設 room：`<樓層> 室裝 申請面積計算：`；ceiling：無。" },
                totalLabel: { type: "string", description: "room 合計前綴，預設 `申請面積合計：`。" },
                lineStyleName: { type: "string", description: "外框 Detail Line 線型名稱（選填）。" },
                splitLineStyleName: { type: "string", description: "分割線線型名稱（選填，預設同外框）。" },
                drawSplitLines: { type: "boolean", description: "是否畫分割線，預設 true。" },
                drawNumbers: { type: "boolean", description: "是否放圓圈編號，預設 true。" },
                drawEdgeLabels: { type: "boolean", description: "是否放邊長文字（cm，垂直邊旋轉 90°），預設 true。" },
                numberSymbolFamilyName: { type: "string", description: "選填：圓圈編號用的 Generic Annotation 族群名稱；未給則用 Text Note ①②③。" },
                numberSymbolTypeName: { type: "string", description: "選填：該族群的類型名稱。" },
                numberParameterName: { type: "string", description: "Generic Annotation 內寫入編號的參數名，預設 `編號`。" },
                labelTextNoteTypeName: { type: "string", description: "編號／邊長文字的 TextNoteType 名稱（預設同 textNoteTypeName）。" },
                labelTextNoteTypeId: { type: "number", description: "編號／邊長文字的 TextNoteType ElementId。" },
                ...textTypeProps,
                dryRun: { type: "boolean", description: "true = 只回傳分割與計算式，不建立視圖。預設 false。" },
            },
        },
    },
    {
        name: "create_walking_distance_review",
        title: "步行距離／重複步距檢討文字",
        description:
            "Walking-distance / repeated-distance review (室裝審查 A2 步行距離、重複步距). Reads Detail Groups named `步行距離L<n>` in the view, sums their main-path Detail Line lengths (m), " +
            "finds the start room (the chain end not in an exit/stair room) and counts segments inside or crossing that room as the repeated distance. " +
            "Produces `L1(往B梯): 12.00+15.50+8.25=35.75<50M.....OK` and `L1: 12.00<25M.....OK` as a Text Note (placeTextNote=false returns the text only).",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "Group 所在平面視圖 ID，預設作用中視圖。" },
                groupNamePrefix: { type: "string", description: "Group 名稱前綴，預設 `步行距離L`（後接數字；數字後的文字如 `(往B梯)` 會當標籤）。" },
                labels: { type: "object", description: "路徑標籤對照，例 {\"L1\":\"往B梯\"}，優先於 Group 名稱後綴。", additionalProperties: { type: "string" } },
                mainPathLineStyle: { type: "string", description: "主路徑線型名稱，預設 `步行距離_主路徑`；找不到時改用群組內所有非箭頭線。" },
                arrowLineStyle: { type: "string", description: "方向箭頭線型名稱（不計入長度），預設 `步行距離_方向箭頭`。" },
                walkingLimitM: { type: "number", description: "步行距離限值（m），預設 50。請依用途與構造確認法規值。" },
                repeatLimitM: { type: "number", description: "重複步距限值（m），預設 25。" },
                roomIds: { type: "array", items: { type: "number" }, description: "判斷用房間；預設取視圖樓層所有房間。" },
                boundaryLocation: { type: "string", enum: ["Center", "Finish", "CoreCenter", "CoreBoundary"], description: "房間範圍邊界位置，預設 Finish。" },
                exitRoomKeywords: { type: "array", items: { type: "string" }, description: "出口（梯）房間名稱關鍵字，用來判斷路徑終點，預設 [\"梯\",\"Stair\",\"STAIR\"]。" },
                repeatMeasure: { type: "string", enum: ["segment", "clipped"], description: "segment（預設，依繪製原則：線段在房間內或與邊界相交即整段計入）或 clipped（只計房間內長度）。" },
                mergeCollinear: { type: "boolean", description: "相連共線線段合併為一項，預設 true。" },
                titlePrefix: { type: "string", description: "標題前綴（如 `B棟 3F`），預設視圖樓層名。標題為 `<前綴> 步行距離檢討：`。" },
                placeTextNote: { type: "boolean", description: "是否建立 Text Note，預設 true；false 只回傳文字。" },
                ...textTypeProps,
            },
        },
    },
    {
        name: "create_fire_compartment_review",
        title: "防火區劃面積檢討文字（建技規 §79）",
        description:
            "Fire-compartment area review text (建技規 §79, 室裝審查 A2 防火區劃檢討). For each compartment, takes either Filled Region ids (boundary is split automatically into ① pieces labelled `①` + `<長>*<寬>=<面積>㎡`, edge lengths in m) " +
            "or manual piece areas, and produces `ⓐ=①+②…` / `=a+b…` / `=合計㎡`, `區劃一ⓐ=850.00㎡≦1500㎡.....OK` and `本層申請區劃為區劃X.....OK` as Text Notes. placeTextNote=false returns the text only.",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "放置文字的視圖 ID，預設作用中視圖。" },
                compartments: {
                    type: "array",
                    description: "區劃清單（ⓐⓑⓒ 依序編碼，分割塊編號跨區劃連續）。",
                    items: {
                        type: "object",
                        properties: {
                            name: { type: "string", description: "區劃名稱，例 `區劃一`。" },
                            filledRegionIds: { type: "array", items: { type: "number" }, description: "此區劃的 Filled Region ID（自動分割計算）。" },
                            pieces: {
                                type: "array",
                                description: "手動分割塊（無 Filled Region 時）。",
                                items: {
                                    type: "object",
                                    properties: {
                                        areaM2: { type: "number", description: "面積（㎡）。" },
                                        expression: { type: "string", description: "選填：算式，例 `12.00*8.50`。" },
                                    },
                                    required: ["areaM2"],
                                },
                            },
                            areaM2: { type: "number", description: "僅有總面積時直接給（無分割塊）。" },
                            sumX: { type: "number", description: "總和式位置 X（mm），預設分割塊中心；無位置時併入檢討文字。" },
                            sumY: { type: "number", description: "總和式位置 Y（mm）。" },
                        },
                        required: ["name"],
                    },
                },
                applicationCompartment: { type: "string", description: "本層申請區劃名稱，例 `區劃二`；產生 `本層申請區劃為區劃二.....OK`。" },
                limitM2: { type: "number", description: "區劃面積上限，預設 1500。" },
                header: { type: "string", description: "檢討標題，預設 `■本層依建築技術規則第79條防火區劃檢討：`。" },
                articleText: { type: "string", description: "選填：標題下的條文文字。" },
                annotatePieces: { type: "boolean", description: "Filled Region 分割塊是否標 `①` + 算式，預設 true。" },
                drawSplitLines: { type: "boolean", description: "是否畫分割線（Detail Line），預設 true。" },
                splitLineStyleName: { type: "string", description: "分割線線型名稱（選填）。" },
                drawEdgeLabels: { type: "boolean", description: "是否標邊長（m，2 位小數），預設 true。" },
                sweepAngleDeg: sweepAngleProp,
                startNumber: { type: "number", description: "分割塊起始編號，預設 1。" },
                startLetterIndex: { type: "number", description: "區劃代號起始（0 = ⓐ），預設 0。" },
                labelTextNoteTypeName: { type: "string", description: "分割塊／總和式文字的 TextNoteType 名稱。" },
                labelTextNoteTypeId: { type: "number", description: "分割塊／總和式文字的 TextNoteType ElementId。" },
                placeTextNote: { type: "boolean", description: "是否建立 Text Note，預設 true；false 只回傳文字。" },
                ...textTypeProps,
            },
            required: ["compartments"],
        },
    },
    {
        name: "set_project_information",
        title: "寫入專案資訊參數（缺少時可建立）",
        description:
            "Write Project Information parameters for the 室裝審查 A1 基本資料 sheet. `fields` maps parameter name → value; 起造人/Owner → built-in Client Name, 申請位置/Address → built-in Project Address, " +
            "other names (地號、原核准使用執照號碼、簽證建築師 …) are looked up by name and, when missing and createMissing=true, created as Text project parameters bound to Project Information. dryRun=true reports what would change.",
        inputSchema: {
            type: "object",
            properties: {
                fields: {
                    type: "object",
                    description: "參數名稱 → 值，例 {\"起造人\":\"○○○\",\"申請位置\":\"…\",\"地號\":\"…\",\"原核准使用執照號碼\":\"…\",\"簽證建築師\":\"…\"}",
                    additionalProperties: { type: "string" },
                },
                createMissing: { type: "boolean", description: "缺少的參數是否建立為文字型 Project Parameter（Instance，綁 Project Information），預設 true。" },
                useBuiltInAliases: { type: "boolean", description: "起造人→Client Name、申請位置→Project Address 對應，預設 true；false 則一律依名稱找/建自訂參數。" },
                dryRun: { type: "boolean", description: "true = 只回報現值與將進行的動作，不寫入。" },
            },
            required: ["fields"],
        },
    },
];
