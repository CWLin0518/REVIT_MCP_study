import { Tool } from "@modelcontextprotocol/sdk/types.js";

const number = { type: "number" };
const id = { type: "integer", minimum: 1 };
const key = { type: "string", minLength: 1, description: "同一視圖內唯一且可重複使用的標註識別字" };
const point = {
    type: "object", additionalProperties: false,
    description: "相對 View.Origin 的模型毫米，u 向視圖右方，v 向視圖上方",
    properties: { u: number, v: number }, required: ["u", "v"],
};
const face = {
    type: "object", additionalProperties: false,
    description: "主模型元素及位於目標平面上的一點，使用 Revit 內部 XYZ 座標（mm）",
    properties: { elementId: id, x: number, y: number, z: number },
    required: ["elementId", "x", "y", "z"],
};

export const dimensionTools: Tool[] = [
    {
        name: "batch_annotate_sections",
        description: "單次交易批量建立多張剖面或立面的原生文字引線及線性／連續尺寸。材料文字左端對齊請給同一欄相同的 u，斜引線為 45°，side 為文字相對於標的的位置。尺寸依模型參照量測。重送相同 key 及內容會沿用既有標註。任一項失敗則整批回滾。",
        inputSchema: {
            type: "object", additionalProperties: false, required: ["views"],
            properties: {
                views: { type: "array", minItems: 1, items: {
                    type: "object", additionalProperties: false, required: ["viewId"],
                    properties: {
                        viewId: id,
                        notes: { type: "array", items: {
                            type: "object", additionalProperties: false,
                            properties: { key, text: { type: "string", minLength: 1 }, position: point,
                                target: point, side: { type: "string", enum: ["left", "right"] }, textTypeId: id },
                            required: ["key", "text", "position", "target", "side"],
                        } },
                        dimensions: { type: "array", items: {
                            type: "object", additionalProperties: false,
                            properties: { key, axis: { type: "string", enum: ["u", "v"] }, position: point, dimensionTypeId: id,
                                references: { type: "array", minItems: 2, description: "依尺寸順序給定兩個以上模型參照。可用 Revit stable representation 或元素加面上點。", items: {
                                    oneOf: [{ type: "string", minLength: 1 }, face],
                                } } },
                            required: ["key", "axis", "position", "references"],
                        } },
                    },
                } },
            },
        },
    },
    {
        name: "create_dimension_by_ray",
        description: "使用射線偵測 (Ray-Casting) 建立尺寸標註。從指定原點向正反方向發射射線，偵測牆面並建立標註。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "目標視圖 ID" },
                origin: {
                    type: "object",
                    description: "射線原點 (通常為房間中心)",
                    properties: { x: { type: "number" }, y: { type: "number" }, z: { type: "number" } },
                    required: ["x", "y"],
                },
                direction: {
                    type: "object",
                    description: "正向射線方向向量",
                    properties: { x: { type: "number" }, y: { type: "number" }, z: { type: "number" } },
                    required: ["x", "y"],
                },
                counterDirection: {
                    type: "object",
                    description: "反向射線方向向量 (若未提供則自動取反)",
                    properties: { x: { type: "number" }, y: { type: "number" }, z: { type: "number" } },
                },
            },
            required: ["viewId", "origin", "direction"],
        },
    },
    {
        name: "create_dimension_by_bounding_box",
        description: "使用房間邊界框自動標註房間淨尺寸（保證100%覆蓋率）",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "視圖 ID" },
                roomId: { type: "number", description: "房間 ID" },
                axis: { type: "string", description: "標註軸向：'X' 或 'Y'", enum: ["X", "Y"] },
                offset: { type: "number", description: "標註線偏移距離 (mm)，默認 500" },
            },
            required: ["viewId", "roomId", "axis"],
        },
    },
    {
        name: "auto_dimension_walls",
        description: "批次自動標註牆段尺寸（不需要 Room）。三種模式：overall_bbox（外圍兩條總長串：top 邊沿 X、right 邊沿 Y，預設）/ chained（同列同排共線牆串成 string dimension）/ per_wall（每牆一條長度標註）。標註用 DetailCurve 當 reference，不抓牆面，但建模一次性場景剛好。常用於 sketch-to-revit 蓋完牆後自動補尺寸。",
        inputSchema: {
            type: "object",
            properties: {
                viewId: { type: "number", description: "目標平面視圖 ID（必須是 ViewPlan）" },
                wallIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "要標註的牆 ElementId 列表（選填，預設為 view 範圍內所有牆）",
                },
                mode: {
                    type: "string",
                    enum: ["overall_bbox", "chained", "per_wall"],
                    description: "標註模式（預設 overall_bbox）",
                },
                offsetMm: {
                    type: "number",
                    description: "標註線偏移距離 (mm)，預設 1500",
                },
            },
            required: ["viewId"],
        },
    },
];
