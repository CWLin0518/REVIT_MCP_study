import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * Filled-region / fill-pattern tools — reclaimed contributor impl (PR #79/#81, Jacky820507).
 * C# handlers: CommandExecutor.FillPatterns.cs (create_rc_filled_region, batch_create_rc_filled_region,
 * convert_drafting_to_model_pattern, auto_convert_rotated_viewport_patterns) and
 * CommandExecutor.RoomFilledRegions.cs (create_room_filled_regions).
 * See domain/rc-filled-region-workflow.md and domain/revit-fill-pattern-conversion.md.
 */
export const fillRegionTools: Tool[] = [
    {
        name: "create_rc_filled_region",
        description: "Create RC (reinforced-concrete) filled-region stickers in the active view by detecting RC element outlines, drawn with an invisible line style so only the hatch shows.",
        inputSchema: {
            type: "object",
            properties: {
                filledRegionTypeName: {
                    type: "string",
                    description: "Name of the FilledRegionType to use for the stickers.",
                    default: "深灰色",
                },
            },
        },
    },
    {
        name: "batch_create_rc_filled_region",
        description: "Batch-create RC filled-region stickers across multiple views, or across every placed viewport on the given sheets.",
        inputSchema: {
            type: "object",
            properties: {
                viewIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "Target view ElementIds to process.",
                },
                sheetNumbers: {
                    type: "array",
                    items: { type: "string" },
                    description: "Sheet numbers whose placed viewports will each be processed.",
                },
                filledRegionTypeName: {
                    type: "string",
                    description: "Name of the FilledRegionType to use for the stickers.",
                    default: "深灰色",
                },
            },
        },
    },
    {
        name: "convert_drafting_to_model_pattern",
        description: "Convert drafting fill patterns to model fill patterns in the document so hatching stays fixed to the model rather than the sheet. Takes no parameters.",
        inputSchema: {
            type: "object",
            properties: {},
        },
    },
    {
        name: "auto_convert_rotated_viewport_patterns",
        description: "Automatically fix fill patterns on rotated viewports so hatch orientation follows the rotation correctly. Takes no parameters.",
        inputSchema: {
            type: "object",
            properties: {},
        },
    },
    {
        name: "list_fill_patterns",
        description: "Read-only: list fill patterns in the document (Id, Name, Target Drafting/Model, IsSolid, and each grid's angle / offset spacing / shift in mm). Use to pick an existing pattern (e.g. a wider-spaced diagonal) before setting a FilledRegionType's Foreground Fill Pattern by Id.",
        inputSchema: {
            type: "object",
            properties: {
                target: {
                    type: "string",
                    enum: ["Drafting", "Model"],
                    description: "Only patterns of this target. Omit for all.",
                },
                nameContains: {
                    type: "string",
                    description: "Only patterns whose name contains this text (case-insensitive).",
                },
            },
        },
    },
    {
        name: "create_room_filled_regions",
        description: "Create filled regions covering rooms in a view (e.g. to colour/mark rooms), optionally clearing previously created markers and setting colour and transparency. 室裝審查: type `室裝_申請範圍` always uses the Room Finish boundary (inner wall face; never shrunk, never wall centreline); `室裝_申請範圍` and `室裝_非申請範圍` are always created with invisible borders.",
        inputSchema: {
            type: "object",
            properties: {
                viewId: {
                    type: "number",
                    description: "Target view ElementId. Defaults to the active view when omitted.",
                },
                roomIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "Optional explicit Room ElementId list. When omitted, rooms in the view are used.",
                },
                clearExisting: {
                    type: "boolean",
                    description: "Remove previously created room filled regions (matched by marker) before creating new ones.",
                },
                marker: {
                    type: "string",
                    description: "Marker/comment tag written onto created filled regions so they can be cleared later.",
                },
                filledRegionTypeName: {
                    type: "string",
                    description: "Name of the FilledRegionType to use. Names starting with `室裝_申請範圍` / `室裝_非申請範圍` trigger the 室裝審查 boundary and invisible-border rules.",
                },
                transparency: {
                    type: "number",
                    description: "Fill transparency, 0-100.",
                },
                color: {
                    type: "object",
                    description: "Fill colour as RGB components (0-255).",
                    properties: {
                        r: { type: "number" },
                        g: { type: "number" },
                        b: { type: "number" },
                    },
                },
                boundaryLocation: {
                    type: "string",
                    enum: ["Center", "Finish", "CoreCenter", "CoreBoundary"],
                    description: "Room boundary location. Default Finish. Forced to Finish (other values ignored with a warning) when filledRegionTypeName is `室裝_申請範圍`; `室裝_非申請範圍` may use Center (wall centreline).",
                },
                applyOverride: {
                    type: "boolean",
                    description: "Default true: override each region in the view with a solid pattern + color + transparency. false: keep the FilledRegionType's own pattern/color (e.g. Diagonal up for 非申請範圍).",
                },
                fillPatternName: {
                    type: "string",
                    description: "Only when the FilledRegionType does not exist and is created: drafting fill pattern name to use (default solid).",
                },
                mergeRegions: {
                    type: "boolean",
                    description: "Union all rooms of this call into ONE filled region (multiple loops) per view. Default true for `室裝_申請範圍` / `室裝_非申請範圍` types, false otherwise. Rooms that cannot be unioned become separate regions (warning).",
                },
                slabAbove: {
                    type: "string",
                    enum: ["none", "covered"],
                    description: "Ceiling-plan scope. covered: keep only the part of each roomIds room that has a slab above (downward faces of Floors / Roofs, openings included, whose bottom lies above level + slabMinHeightM and up to the next building-story level at least slabMinStoryGapM above + slabSearchExtraM, thickness >= slabMinThicknessMm; view phase New/Existing). Each slab face is subtracted from the room one by one (no slab union; failed subtraction retried with the footprint grown 1mm). Rooms whose boundary cannot be extruded fall back to per-loop horizontal bands unioned (area checked). Default none.",
                },
                uncoveredFromRoomIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "Rooms (Finish boundary) whose part WITHOUT slab above is added to this region. Use on the `室裝_非申請範圍` call with the application rooms so ceiling scope + non-scope tile exactly.",
                },
                slabMinHeightM: { type: "number", description: "Slab bottom must be higher than level + this (m). Default 1.0 (excludes the room's own floor slab)." },
                slabSearchExtraM: { type: "number", description: "Slab bottom may be up to the next building-story level (at least slabMinStoryGapM above) + this (m). Default 1.5." },
                slabMinStoryGapM: { type: "number", description: "Next building-story level used for the search top must be at least this far above the room level (m); skips interleaved levels of another building. Default 2.1." },
                geometryEngine: { type: "string", enum: ["polygon", "solid"], description: "Merge / slab-trim geometry. polygon (default): room boundaries and slab faces become polylines (arcs tessellated, restored to true arcs when drawn) and are unioned / intersected / subtracted in 2D with Clipper2 at 0.01mm precision, then ONE new union boundary is drawn; coincident or mm-misaligned room edges (rooms split by room separation lines) do not fail. solid: legacy Revit solid Boolean path." },
                mergeGapMm: { type: "number", description: "polygon engine: gaps narrower than this between merged pieces are closed (grow then shrink by half); slivers under 1mm are removed. Default 5." },
                minPieceAreaM2: { type: "number", description: "polygon engine: drop islands/holes smaller than this. Default 0.01." },
                slabIncludeBeams: { type: "boolean", description: "Also treat Structural Framing (beam) bottoms as covering (floors cut by beams or drawn to beam edges leave strips under beams). Thickness filter not applied to beams. Default true." },
                includeAdjacentCeilings: { type: "boolean", description: "polygon engine: add Ceilings on the same level (view phase New/Existing) that lie partly outside the application rooms, touch them within ceilingAdjacentMm, and overlap other (non-listed) rooms by no more than max(0.02 m², 2%) — e.g. beam-soffit finish strips over walls. Clipped by slab/beam cover. Default true when slabAbove='covered' for 室裝_申請範圍." },
                ceilingAdjacentMm: { type: "number", description: "Max gap between an adjacent ceiling and the application rooms. Default 50." },
                slabMinThicknessMm: { type: "number", description: "Floors/Roofs thinner than this (type default thickness, else bbox height) are not slabs, e.g. 30mm finish panels. Default 100." },
                slabSearchTopM: { type: "number", description: "Override: slab bottom up to level + this (m)." },
                slabIncludeRoofs: { type: "boolean", description: "Also treat Roofs as slab above. Default true." },
                dryRun: {
                    type: "boolean",
                    description: "Compute everything, report per-room RoomAreaM2 / SlabCoveredAreaM2 / FilledAreaM2 and the slabs found, then roll back (nothing written).",
                },
            },
        },
    },
];
