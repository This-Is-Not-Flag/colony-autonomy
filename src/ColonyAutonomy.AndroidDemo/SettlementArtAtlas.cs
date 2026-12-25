using System;
using System.Collections.Generic;
using Android.Graphics;
using ColonyAutonomy.Simulation2D;

namespace ColonyAutonomy.AndroidDemo;

/// <summary>
/// Original pre-baked illustrated miniature settlement art atlas generated cleanly in-memory at startup
/// (warm wood, earth, muted moss/sage grass, pale limestone, cool water, articulated human directional
/// sprites, differentiated architecture, and smooth organic terrain with worn footpaths — zero binary
/// assets committed to Git and zero per-frame Shader/Path allocations during gameplay).
/// </summary>
public sealed class SettlementArtAtlas : IDisposable
{
    public const int TerrainTilePx = 48;
    public const int StructureSpritePx = 96;
    public const int CropSpritePx = 64;
    public const int VillagerSpritePx = 64;

    // Pre-baked static/semi-static illustrated world map (terrain + riverbanks + footpaths + soil edges)
    private Bitmap? _worldMapBitmap;
    private int _cachedSeed = int.MinValue;
    private int _cachedLayoutVersion = -1;
    private int _cachedW;
    private int _cachedH;

    // Pre-baked illustrated sprites
    public Bitmap StockpileSprite { get; }
    public Bitmap HearthSprite { get; }
    public Bitmap CabinSprite { get; }
    public Bitmap MedicalTentSprite { get; }
    public Bitmap WatchtowerSprite { get; }
    public Bitmap[] BlueprintStages { get; }
    public Bitmap[] CropStages { get; }
    public Bitmap PineTreeSprite { get; }
    public Bitmap OakTreeSprite { get; }
    public Bitmap BoulderSpriteA { get; }
    public Bitmap BoulderSpriteB { get; }
    public Bitmap BerryBushSprite { get; }

    // Villager directional miniature sprites: [role 0..5, facing 0=Right/1=Left, frame 0=Idle/1=StepA/2=StepB]
    private readonly Bitmap[,,] _villagers = new Bitmap[6, 2, 3];
    // Raider directional sprites: [facing 0=Right/1=Left, frame 0..1]
    private readonly Bitmap[,] _raiders = new Bitmap[2, 2];

    public SettlementArtAtlas()
    {
        StockpileSprite = BakeStockpileDepot();
        HearthSprite = BakeHearthKitchen();
        CabinSprite = BakeShelterCabin();
        MedicalTentSprite = BakeMedicalTent();
        WatchtowerSprite = BakeWatchtower();

        BlueprintStages =
        [
            BakeBlueprintStage(0),
            BakeBlueprintStage(1),
            BakeBlueprintStage(2),
        ];

        CropStages =
        [
            BakeCropStage(0),
            BakeCropStage(1),
            BakeCropStage(2),
            BakeCropStage(3),
        ];

        PineTreeSprite = BakePineTree();
        OakTreeSprite = BakeOakTree();
        BoulderSpriteA = BakeBoulder(variant: 0);
        BoulderSpriteB = BakeBoulder(variant: 1);
        BerryBushSprite = BakeBerryBush();

        for (int role = 0; role < 6; role++)
        {
            for (int facing = 0; facing < 2; facing++)
            {
                for (int frame = 0; frame < 3; frame++)
                {
                    _villagers[role, facing, frame] = BakeVillagerSprite(role, facingLeft: facing == 1, frame);
                }
            }
        }

        for (int facing = 0; facing < 2; facing++)
        {
            for (int frame = 0; frame < 2; frame++)
            {
                _raiders[facing, frame] = BakeRaiderSprite(facingLeft: facing == 1, frame);
            }
        }
    }

    public Bitmap GetVillagerSprite(int roleIndex, bool facingLeft, int frame) =>
        _villagers[Math.Abs(roleIndex) % 6, facingLeft ? 1 : 0, Math.Abs(frame) % 3];

    public Bitmap GetRaiderSprite(bool facingLeft, int frame) =>
        _raiders[facingLeft ? 1 : 0, Math.Abs(frame) % 2];

    public Bitmap EnsureWorldMapBitmap(ColonySettlement2D world)
    {
        if (_worldMapBitmap is not null &&
            !_worldMapBitmap.IsRecycled &&
            _cachedSeed == world.Seed &&
            _cachedLayoutVersion == world.TerrainLayoutVersion &&
            _cachedW == world.MapWidth &&
            _cachedH == world.MapHeight)
        {
            return _worldMapBitmap;
        }

        _worldMapBitmap?.Recycle();
        _worldMapBitmap?.Dispose();

        int bmpW = world.MapWidth * TerrainTilePx;
        int bmpH = world.MapHeight * TerrainTilePx;
        _worldMapBitmap = Bitmap.CreateBitmap(bmpW, bmpH, Bitmap.Config.Rgb565!);
        _cachedSeed = world.Seed;
        _cachedLayoutVersion = world.TerrainLayoutVersion;
        _cachedW = world.MapWidth;
        _cachedH = world.MapHeight;

        PaintIllustratedTerrain(_worldMapBitmap, world);
        return _worldMapBitmap;
    }

    private static void PaintIllustratedTerrain(Bitmap target, ColonySettlement2D world)
    {
        using var canvas = new Canvas(target);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        int w = target.Width;
        int h = target.Height;
        float t = TerrainTilePx;

        // 1. Warm muted moss-sage meadow base with gentle sunlit gradient
        using (var bgShader = new LinearGradient(
            0f, 0f, w, h,
            Color.Rgb(98, 120, 86),
            Color.Rgb(76, 98, 70),
            Shader.TileMode.Clamp!))
        {
            fill.SetShader(bgShader);
            canvas.DrawRect(0f, 0f, w, h, fill);
            fill.SetShader(null);
        }

        // 2. Soft feathered watercolor meadow patches, timber-glade shade, and sunlit clearings (ZERO hard circle edges!)
        for (int ty = 0; ty < world.MapHeight; ty++)
        {
            for (int tx = 0; tx < world.MapWidth; tx++)
            {
                uint hash = Hash2D(tx, ty, world.Seed);
                float cx = (tx + 0.5f) * t;
                float cy = (ty + 0.5f) * t;
                TerrainKind terrain = world.GetTerrain(tx, ty);

                if (terrain == TerrainKind.TimberGlade)
                {
                    DrawSoftRadialPatch(canvas, fill, cx, cy, t * 1.45f, Color.Argb(96, 44, 66, 44));
                }
                else if (terrain == TerrainKind.StoneRidge)
                {
                    DrawSoftRadialPatch(canvas, fill, cx, cy, t * 1.35f, Color.Argb(175, 118, 122, 116));
                    DrawSoftRadialPatch(canvas, fill, cx - (t * 0.14f), cy - (t * 0.12f), t * 0.72f, Color.Argb(95, 168, 172, 164));
                }
                else if ((hash & 7U) == 0U)
                {
                    float rad = t * (1.25f + ((hash & 15U) * 0.04f));
                    DrawSoftRadialPatch(canvas, fill, cx, cy, rad, Color.Argb(62, 148, 166, 108));
                }
                else if ((hash & 7U) == 3U)
                {
                    DrawSoftRadialPatch(canvas, fill, cx, cy, t * 1.30f, Color.Argb(54, 58, 78, 50));
                }
            }
        }

        // 3. Soft organic fertile farmland loam patch with timber border posts
        var farmRect = new RectF(8.0f * t, 13.0f * t, 15.0f * t, 19.0f * t);
        fill.Color = Color.Argb(145, 96, 76, 56);
        canvas.DrawRoundRect(farmRect, t * 0.55f, t * 0.55f, fill);
        farmRect.Inset(t * 0.15f, t * 0.15f);
        fill.Color = Color.Argb(175, 108, 84, 60);
        canvas.DrawRoundRect(farmRect, t * 0.45f, t * 0.45f, fill);
        stroke.Color = Color.Argb(135, 138, 108, 76);
        stroke.StrokeWidth = 3.0f;
        canvas.DrawRoundRect(farmRect, t * 0.45f, t * 0.45f, stroke);

        // 4. Smooth curved mountain creek with sandy pebble banks, shallow teal edge, and cool slate-blue current
        using var riverPath = new Path();
        for (int y = -1; y <= world.MapHeight + 1; y++)
        {
            float rx = (27.5f + (MathF.Sin(y * 0.35f) * 1.4f)) * t;
            float ry = (y + 0.5f) * t;
            if (y == -1)
            {
                riverPath.MoveTo(rx, ry);
            }
            else
            {
                riverPath.LineTo(rx, ry);
            }
        }

        stroke.StrokeCap = Paint.Cap.Round;
        stroke.StrokeJoin = Paint.Join.Round;

        // Warm pebble/sand bank
        stroke.Color = Color.Rgb(166, 154, 126);
        stroke.StrokeWidth = t * 3.15f;
        canvas.DrawPath(riverPath, stroke);

        // Damp mossy bank edge
        stroke.Color = Color.Rgb(126, 124, 98);
        stroke.StrokeWidth = t * 2.70f;
        canvas.DrawPath(riverPath, stroke);

        // Shallow turquoise water
        stroke.Color = Color.Rgb(78, 134, 146);
        stroke.StrokeWidth = t * 2.28f;
        canvas.DrawPath(riverPath, stroke);

        // Deep cool creek current
        stroke.Color = Color.Rgb(54, 104, 122);
        stroke.StrokeWidth = t * 1.50f;
        canvas.DrawPath(riverPath, stroke);

        // Subtle riverbank pebbles & cattail reeds
        for (int y = 0; y < world.MapHeight; y++)
        {
            float cx = (27.5f + (MathF.Sin(y * 0.35f) * 1.4f)) * t;
            float cy = (y + 0.5f) * t;
            fill.Color = Color.Rgb(192, 184, 162);
            canvas.DrawCircle(cx - (t * 1.32f), cy + ((y % 3) * 5f - 5f), 4.5f, fill);
            fill.Color = Color.Rgb(72, 104, 62);
            canvas.DrawCircle(cx - (t * 1.52f), cy - 4f, 6.0f, fill);
        }

        // 5. Worn warm-ochre dirt courtyard & footpaths connecting settlement center to cabins, crops, medical tent & towers
        float hubX = 15.0f * t;
        float hubY = 11.5f * t;

        // Central trampled courtyard around Hearth, Depot & Medical Tent
        fill.Color = Color.Argb(155, 152, 132, 98);
        canvas.DrawOval(new RectF(12.2f * t, 10.1f * t, 18.6f * t, 12.9f * t), fill);
        fill.Color = Color.Argb(120, 170, 150, 114);
        canvas.DrawOval(new RectF(12.7f * t, 10.5f * t, 18.1f * t, 12.5f * t), fill);

        // Footpaths to every built structure (soft outer edge + warm packed center)
        IReadOnlyList<Structure2D> structures = world.Structures;
        for (int i = 0; i < structures.Count; i++)
        {
            Structure2D s = structures[i];
            if (s.Kind == StructureKind.StockpileDepot || s.Kind == StructureKind.HearthKitchen)
            {
                continue;
            }

            float sx = (s.TileX + 0.5f) * t;
            float sy = (s.TileY + 0.5f) * t;
            float midX = ((hubX + sx) * 0.5f) + (((s.Id % 3) - 1) * t * 0.35f);
            float midY = ((hubY + sy) * 0.5f) + ((((s.Id + 1) % 3) - 1) * t * 0.25f);

            using var pathCurve = new Path();
            pathCurve.MoveTo(hubX, hubY);
            pathCurve.QuadTo(midX, midY, sx, sy);

            stroke.Color = Color.Argb(s.IsBlueprint ? 55 : 105, 134, 114, 84);
            stroke.StrokeWidth = s.Kind == StructureKind.CropPlot ? t * 0.36f : t * 0.46f;
            canvas.DrawPath(pathCurve, stroke);

            stroke.Color = Color.Argb(s.IsBlueprint ? 45 : 125, 166, 145, 108);
            stroke.StrokeWidth = s.Kind == StructureKind.CropPlot ? t * 0.20f : t * 0.26f;
            canvas.DrawPath(pathCurve, stroke);
        }

        // 6. Delicate grass tufts & tiny meadow wildflowers for rich illustrated miniature scale
        stroke.StrokeWidth = 1.8f;
        for (int ty = 0; ty < world.MapHeight; ty++)
        {
            for (int tx = 0; tx < world.MapWidth; tx++)
            {
                TerrainKind terrain = world.GetTerrain(tx, ty);
                if (terrain is TerrainKind.WaterCreek or TerrainKind.FertileSoil)
                {
                    continue;
                }

                uint hsh = Hash2D(tx * 3 + 7, ty * 5 + 11, world.Seed);
                float gx = (tx + 0.2f + ((hsh & 31U) / 50.0f)) * t;
                float gy = (ty + 0.2f + (((hsh >> 5) & 31U) / 50.0f)) * t;

                // Small 3-blade grass tuft
                if ((hsh & 3U) == 0U)
                {
                    stroke.Color = Color.Argb(115, 60, 82, 52);
                    canvas.DrawLine(gx, gy, gx - 3f, gy - 6f, stroke);
                    canvas.DrawLine(gx, gy, gx + 1f, gy - 7f, stroke);
                    canvas.DrawLine(gx, gy, gx + 4f, gy - 5f, stroke);
                }
                else if ((hsh & 15U) == 5U && terrain == TerrainKind.Meadow)
                {
                    // Subtle warm wildflower dot
                    fill.Color = (hsh & 16U) == 0U ? Color.Argb(160, 238, 228, 178) : Color.Argb(145, 224, 186, 102);
                    canvas.DrawCircle(gx, gy, 2.4f, fill);
                }
            }
        }
    }

    private static Bitmap BakeShelterCabin()
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        // Soft ambient ground shadow
        fill.Color = Color.Argb(92, 20, 26, 18);
        c.DrawRoundRect(new RectF(14f, 24f, 88f, 88f), 10f, 10f, fill);

        // Pale stone foundation plinth + stone doorstep
        fill.Color = Color.Rgb(152, 156, 148);
        c.DrawRoundRect(new RectF(12f, 44f, 82f, 84f), 6f, 6f, fill);
        fill.Color = Color.Rgb(178, 176, 164);
        c.DrawRoundRect(new RectF(50f, 78f, 68f, 88f), 3f, 3f, fill);

        // Warm log-timber cabin walls
        fill.Color = Color.Rgb(146, 104, 68);
        c.DrawRect(15f, 44f, 79f, 81f, fill);
        // Horizontal log course lines
        stroke.Color = Color.Rgb(102, 70, 44);
        stroke.StrokeWidth = 1.6f;
        for (float ly = 52f; ly <= 76f; ly += 6f)
        {
            c.DrawLine(15f, ly, 79f, ly, stroke);
        }

        // Corner timber notches
        fill.Color = Color.Rgb(118, 80, 50);
        c.DrawRect(12f, 46f, 18f, 80f, fill);
        c.DrawRect(76f, 46f, 82f, 80f, fill);

        // Recessed oak door with dark arch & brass handle
        fill.Color = Color.Rgb(84, 54, 34);
        c.DrawRoundRect(new RectF(51f, 56f, 67f, 81f), 4f, 4f, fill);
        stroke.Color = Color.Rgb(126, 86, 54);
        stroke.StrokeWidth = 2.0f;
        c.DrawRoundRect(new RectF(51f, 56f, 67f, 81f), 4f, 4f, stroke);
        fill.Color = Color.Rgb(226, 188, 102);
        c.DrawCircle(63f, 69f, 1.8f, fill);

        // Warm glowing multipane window
        fill.Color = Color.Rgb(246, 206, 114);
        c.DrawRoundRect(new RectF(23f, 55f, 41f, 70f), 2.5f, 2.5f, fill);
        stroke.Color = Color.Rgb(96, 64, 38);
        stroke.StrokeWidth = 2.0f;
        c.DrawRoundRect(new RectF(23f, 55f, 41f, 70f), 2.5f, 2.5f, stroke);
        c.DrawLine(32f, 55f, 32f, 70f, stroke);
        c.DrawLine(23f, 62.5f, 41f, 62.5f, stroke);

        // Steeply pitched cedar-terracotta gabled roof (left sunlit slope, right shaded slope)
        using (var leftRoof = new Path())
        {
            leftRoof.MoveTo(47f, 10f);
            leftRoof.LineTo(8f, 48f);
            leftRoof.LineTo(47f, 48f);
            leftRoof.Close();
            fill.Color = Color.Rgb(178, 102, 68);
            c.DrawPath(leftRoof, fill);
        }

        using (var rightRoof = new Path())
        {
            rightRoof.MoveTo(47f, 10f);
            rightRoof.LineTo(86f, 48f);
            rightRoof.LineTo(47f, 48f);
            rightRoof.Close();
            fill.Color = Color.Rgb(142, 76, 50);
            c.DrawPath(rightRoof, fill);
        }

        // Subtle roof shingle rows
        stroke.Color = Color.Argb(85, 76, 36, 22);
        stroke.StrokeWidth = 1.6f;
        for (float ry = 22f; ry <= 44f; ry += 7f)
        {
            float half = ((ry - 10f) / 38f) * 38f;
            c.DrawLine(47f - half, ry, 47f + half, ry, stroke);
        }

        // Roof outline & wooden gable ridge trim
        using (var roofOutline = new Path())
        {
            roofOutline.MoveTo(47f, 10f);
            roofOutline.LineTo(86f, 48f);
            roofOutline.LineTo(8f, 48f);
            roofOutline.Close();
            stroke.Color = Color.Rgb(86, 46, 30);
            stroke.StrokeWidth = 2.4f;
            c.DrawPath(roofOutline, stroke);
        }

        // Pale limestone chimney on right slope
        fill.Color = Color.Rgb(166, 170, 164);
        c.DrawRect(62f, 16f, 73f, 34f, fill);
        fill.Color = Color.Rgb(126, 130, 124);
        c.DrawRect(60f, 14f, 75f, 19f, fill);
        stroke.Color = Color.Rgb(84, 88, 84);
        stroke.StrokeWidth = 1.5f;
        c.DrawRect(62f, 16f, 73f, 34f, stroke);

        return bmp;
    }

    private static Bitmap BakeBlueprintStage(int stage)
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        // Cleared warm earth pad
        fill.Color = Color.Argb(130, 134, 112, 82);
        c.DrawRoundRect(new RectF(12f, 16f, 84f, 84f), 8f, 8f, fill);

        // Hemp guide string perimeter
        stroke.Color = Color.Argb(200, 232, 214, 164);
        stroke.StrokeWidth = 2.2f;
        stroke.SetPathEffect(new DashPathEffect([7f, 5f], 0f));
        c.DrawRoundRect(new RectF(14f, 18f, 82f, 82f), 5f, 5f, stroke);
        stroke.SetPathEffect(null);

        // 4 driven wooden corner stakes
        fill.Color = Color.Rgb(124, 86, 52);
        c.DrawCircle(15f, 19f, 4.5f, fill);
        c.DrawCircle(81f, 19f, 4.5f, fill);
        c.DrawCircle(15f, 81f, 4.5f, fill);
        c.DrawCircle(81f, 81f, 4.5f, fill);

        if (stage == 0)
        {
            // Foundation stones + stacked cut lumber pile
            fill.Color = Color.Rgb(166, 170, 162);
            c.DrawRoundRect(new RectF(20f, 60f, 36f, 74f), 3f, 3f, fill);
            c.DrawRoundRect(new RectF(39f, 64f, 54f, 75f), 3f, 3f, fill);
            fill.Color = Color.Rgb(180, 134, 84);
            c.DrawRect(24f, 30f, 72f, 37f, fill);
            c.DrawRect(26f, 39f, 70f, 46f, fill);
        }
        else if (stage == 1)
        {
            // Half-built timber frame walls & crossbeams
            fill.Color = Color.Rgb(156, 114, 72);
            c.DrawRect(18f, 48f, 78f, 78f, fill);
            stroke.Color = Color.Rgb(104, 72, 44);
            stroke.StrokeWidth = 2.4f;
            c.DrawRect(18f, 48f, 78f, 78f, stroke);
            c.DrawLine(18f, 63f, 78f, 63f, stroke);
            // Vertical timber scaffolding posts
            fill.Color = Color.Rgb(192, 148, 96);
            c.DrawRect(16f, 26f, 22f, 78f, fill);
            c.DrawRect(74f, 26f, 80f, 78f, fill);
            c.DrawRect(45f, 22f, 51f, 78f, fill);
        }
        else
        {
            // Full cabin walls + exposed wooden roof rafters & builder's ladder
            fill.Color = Color.Rgb(148, 106, 68);
            c.DrawRect(16f, 44f, 80f, 80f, fill);
            stroke.Color = Color.Rgb(186, 142, 92);
            stroke.StrokeWidth = 3.2f;
            for (float x = 22f; x <= 74f; x += 13f)
            {
                c.DrawLine(48f, 14f, x, 46f, stroke);
            }

            stroke.Color = Color.Rgb(118, 82, 48);
            stroke.StrokeWidth = 2.4f;
            c.DrawLine(14f, 46f, 82f, 46f, stroke);
            // Tiny wooden ladder leaning on wall
            c.DrawLine(62f, 48f, 66f, 82f, stroke);
            c.DrawLine(71f, 48f, 75f, 82f, stroke);
            for (float r = 54f; r <= 76f; r += 7f)
            {
                c.DrawLine(63f, r, 73f, r, stroke);
            }
        }

        return bmp;
    }

    private static Bitmap BakeHearthKitchen()
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        // Warm cobblestone hearth pad
        fill.Color = Color.Argb(185, 134, 130, 118);
        c.DrawCircle(48f, 50f, 38f, fill);
        stroke.Color = Color.Rgb(98, 94, 86);
        stroke.StrokeWidth = 2.2f;
        c.DrawCircle(48f, 50f, 38f, stroke);

        // Stacked firewood logs on left
        fill.Color = Color.Rgb(138, 92, 54);
        c.DrawRoundRect(new RectF(10f, 58f, 30f, 76f), 4f, 4f, fill);
        fill.Color = Color.Rgb(184, 138, 90);
        c.DrawCircle(15f, 64f, 3.5f, fill);
        c.DrawCircle(23f, 64f, 3.5f, fill);
        c.DrawCircle(19f, 70f, 3.5f, fill);

        // Timber prep bench on right
        fill.Color = Color.Rgb(152, 112, 72);
        c.DrawRoundRect(new RectF(68f, 34f, 86f, 66f), 4f, 4f, fill);
        stroke.Color = Color.Rgb(96, 68, 42);
        stroke.StrokeWidth = 1.8f;
        c.DrawRoundRect(new RectF(68f, 34f, 86f, 66f), 4f, 4f, stroke);

        // Dressed stone firepit ring
        for (int i = 0; i < 10; i++)
        {
            float ang = (i / 10.0f) * 6.283f;
            float sx = 48f + (MathF.Cos(ang) * 21f);
            float sy = 50f + (MathF.Sin(ang) * 21f);
            fill.Color = (i & 1) == 0 ? Color.Rgb(166, 168, 160) : Color.Rgb(142, 146, 138);
            c.DrawCircle(sx, sy, 6.2f, fill);
            stroke.Color = Color.Rgb(86, 88, 82);
            stroke.StrokeWidth = 1.4f;
            c.DrawCircle(sx, sy, 6.2f, stroke);
        }

        // Charred ash bed & warm glowing embers
        fill.Color = Color.Rgb(64, 52, 46);
        c.DrawCircle(48f, 50f, 16f, fill);
        fill.Color = Color.Rgb(218, 92, 34);
        c.DrawCircle(48f, 50f, 10f, fill);

        // Iron tripod & dark cast-iron stew pot over the hearth
        stroke.Color = Color.Rgb(46, 48, 52);
        stroke.StrokeWidth = 2.8f;
        c.DrawLine(48f, 22f, 32f, 54f, stroke);
        c.DrawLine(48f, 22f, 64f, 54f, stroke);
        c.DrawLine(48f, 22f, 48f, 42f, stroke);
        fill.Color = Color.Rgb(54, 58, 62);
        c.DrawCircle(48f, 46f, 8.5f, fill);
        fill.Color = Color.Rgb(214, 152, 66);
        c.DrawCircle(48f, 46f, 5.2f, fill);

        return bmp;
    }

    private static Bitmap BakeStockpileDepot()
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        // Shadow
        fill.Color = Color.Argb(85, 22, 26, 18);
        c.DrawRoundRect(new RectF(11f, 17f, 89f, 88f), 8f, 8f, fill);

        // Elevated timber plank deck
        fill.Color = Color.Rgb(142, 110, 76);
        c.DrawRoundRect(new RectF(9f, 14f, 86f, 84f), 6f, 6f, fill);
        stroke.Color = Color.Rgb(98, 72, 46);
        stroke.StrokeWidth = 1.6f;
        for (float px = 18f; px <= 78f; px += 9f)
        {
            c.DrawLine(px, 15f, px, 83f, stroke);
        }

        stroke.StrokeWidth = 2.4f;
        c.DrawRoundRect(new RectF(9f, 14f, 86f, 84f), 6f, 6f, stroke);

        // Stacked timber logs (left)
        fill.Color = Color.Rgb(126, 82, 46);
        c.DrawRoundRect(new RectF(15f, 46f, 43f, 76f), 4f, 4f, fill);
        fill.Color = Color.Rgb(186, 142, 92);
        for (float ly = 51f; ly <= 71f; ly += 8f)
        {
            c.DrawLine(17f, ly, 41f, ly, stroke);
            c.DrawCircle(18f, ly, 3.0f, fill);
        }

        // Cut pale limestone blocks (right)
        fill.Color = Color.Rgb(176, 180, 174);
        c.DrawRoundRect(new RectF(50f, 48f, 80f, 76f), 3f, 3f, fill);
        stroke.Color = Color.Rgb(110, 114, 110);
        stroke.StrokeWidth = 1.6f;
        c.DrawLine(65f, 48f, 65f, 76f, stroke);
        c.DrawLine(50f, 62f, 80f, 62f, stroke);

        // Warm linen rain awning covering upper half + grain sacks
        fill.Color = Color.Rgb(218, 206, 176);
        c.DrawRoundRect(new RectF(11f, 12f, 84f, 42f), 5f, 5f, fill);
        fill.Color = Color.Rgb(194, 180, 148);
        c.DrawRect(11f, 28f, 84f, 42f, fill);
        stroke.Color = Color.Rgb(124, 108, 82);
        stroke.StrokeWidth = 2.2f;
        c.DrawRoundRect(new RectF(11f, 12f, 84f, 42f), 5f, 5f, stroke);

        // Corner timber support posts
        fill.Color = Color.Rgb(92, 62, 38);
        c.DrawCircle(14f, 16f, 4.0f, fill);
        c.DrawCircle(81f, 16f, 4.0f, fill);
        c.DrawCircle(14f, 80f, 4.0f, fill);
        c.DrawCircle(81f, 80f, 4.0f, fill);

        return bmp;
    }

    private static Bitmap BakeMedicalTent()
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        // Ground shadow
        fill.Color = Color.Argb(85, 20, 26, 18);
        c.DrawOval(new RectF(12f, 24f, 88f, 86f), fill);

        // Guy-ropes staked to corners
        stroke.Color = Color.Rgb(142, 126, 98);
        stroke.StrokeWidth = 1.8f;
        c.DrawLine(18f, 24f, 8f, 16f, stroke);
        c.DrawLine(78f, 24f, 88f, 16f, stroke);
        c.DrawLine(18f, 76f, 8f, 84f, stroke);
        c.DrawLine(78f, 76f, 88f, 84f, stroke);

        // Warm unbleached linen pitched tent (left sunlit, right softly shaded)
        fill.Color = Color.Rgb(234, 228, 210);
        c.DrawRoundRect(new RectF(15f, 18f, 48f, 78f), 7f, 7f, fill);
        fill.Color = Color.Rgb(208, 200, 178);
        c.DrawRoundRect(new RectF(46f, 18f, 81f, 78f), 7f, 7f, fill);

        // Wooden central ridge beam & border
        stroke.Color = Color.Rgb(126, 108, 86);
        stroke.StrokeWidth = 2.4f;
        c.DrawRoundRect(new RectF(15f, 18f, 81f, 78f), 7f, 7f, stroke);
        stroke.Color = Color.Rgb(118, 84, 52);
        stroke.StrokeWidth = 3.2f;
        c.DrawLine(48f, 15f, 48f, 81f, stroke);

        // Muted crimson healer cross emblem
        fill.Color = Color.Rgb(186, 64, 58);
        c.DrawRoundRect(new RectF(43f, 34f, 53f, 62f), 2f, 2f, fill);
        c.DrawRoundRect(new RectF(34f, 43f, 62f, 53f), 2f, 2f, fill);

        return bmp;
    }

    private static Bitmap BakeWatchtower()
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        // Cast tower shadow
        fill.Color = Color.Argb(96, 18, 22, 18);
        c.DrawOval(new RectF(16f, 26f, 88f, 88f), fill);

        // Stone base & cross-braced timber legs
        fill.Color = Color.Rgb(138, 144, 142);
        c.DrawRoundRect(new RectF(20f, 58f, 76f, 84f), 5f, 5f, fill);
        stroke.Color = Color.Rgb(94, 66, 42);
        stroke.StrokeWidth = 3.8f;
        c.DrawLine(26f, 46f, 24f, 80f, stroke);
        c.DrawLine(70f, 46f, 72f, 80f, stroke);
        c.DrawLine(26f, 54f, 70f, 76f, stroke);
        c.DrawLine(70f, 54f, 26f, 76f, stroke);

        // Crenellated timber-and-stone lookout gallery
        fill.Color = Color.Rgb(150, 114, 78);
        c.DrawRoundRect(new RectF(14f, 18f, 82f, 58f), 6f, 6f, fill);
        fill.Color = Color.Rgb(116, 86, 56);
        c.DrawRect(22f, 26f, 74f, 50f, fill);

        // Battlement merlons around rim
        fill.Color = Color.Rgb(180, 146, 102);
        c.DrawRect(13f, 16f, 25f, 24f, fill);
        c.DrawRect(42f, 16f, 54f, 24f, fill);
        c.DrawRect(71f, 16f, 83f, 24f, fill);
        c.DrawRect(13f, 52f, 25f, 60f, fill);
        c.DrawRect(42f, 52f, 54f, 60f, fill);
        c.DrawRect(71f, 52f, 83f, 60f, fill);

        stroke.Color = Color.Rgb(76, 52, 34);
        stroke.StrokeWidth = 2.2f;
        c.DrawRoundRect(new RectF(14f, 18f, 82f, 58f), 6f, 6f, stroke);

        // Warm lookout brazier & fluttering terracotta pennant
        fill.Color = Color.Rgb(242, 178, 72);
        c.DrawCircle(48f, 38f, 6.5f, fill);
        stroke.Color = Color.Rgb(74, 52, 34);
        stroke.StrokeWidth = 2.4f;
        c.DrawLine(76f, 8f, 76f, 32f, stroke);
        using (var flag = new Path())
        {
            flag.MoveTo(76f, 9f);
            flag.LineTo(92f, 14f);
            flag.LineTo(76f, 20f);
            flag.Close();
            fill.Color = Color.Rgb(192, 76, 58);
            c.DrawPath(flag, fill);
        }

        return bmp;
    }

    private static Bitmap BakeCropStage(int stage)
    {
        var bmp = Bitmap.CreateBitmap(CropSpritePx, CropSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        // Warm tilled earth plot with low wooden edge
        fill.Color = Color.Rgb(92, 68, 46);
        c.DrawRoundRect(new RectF(4f, 4f, 60f, 60f), 6f, 6f, fill);
        stroke.Color = Color.Rgb(126, 98, 68);
        stroke.StrokeWidth = 2.0f;
        c.DrawRoundRect(new RectF(4f, 4f, 60f, 60f), 6f, 6f, stroke);

        // Furrow ridges
        stroke.Color = Color.Rgb(72, 52, 34);
        stroke.StrokeWidth = 3.0f;
        for (float ry = 15f; ry <= 51f; ry += 12f)
        {
            c.DrawLine(9f, ry, 55f, ry, stroke);
        }

        // 4 organic growth stages
        for (float ry = 15f; ry <= 51f; ry += 12f)
        {
            for (float rx = 14f; rx <= 50f; rx += 9f)
            {
                if (stage == 0)
                {
                    fill.Color = Color.Rgb(176, 152, 102);
                    c.DrawCircle(rx, ry, 1.8f, fill);
                }
                else if (stage == 1)
                {
                    fill.Color = Color.Rgb(108, 154, 78);
                    c.DrawOval(new RectF(rx - 3.2f, ry - 4.2f, rx + 3.2f, ry + 1.8f), fill);
                }
                else if (stage == 2)
                {
                    fill.Color = Color.Rgb(84, 138, 66);
                    c.DrawCircle(rx, ry - 1.5f, 4.4f, fill);
                    fill.Color = Color.Rgb(124, 174, 86);
                    c.DrawCircle(rx - 1.2f, ry - 2.8f, 2.4f, fill);
                }
                else
                {
                    // Lush golden ripe wheat sheaves
                    fill.Color = Color.Rgb(186, 148, 56);
                    c.DrawOval(new RectF(rx - 4.2f, ry - 6.2f, rx + 4.2f, ry + 2.4f), fill);
                    fill.Color = Color.Rgb(234, 198, 92);
                    c.DrawCircle(rx - 0.8f, ry - 3.6f, 2.8f, fill);
                }
            }
        }

        return bmp;
    }

    private static Bitmap BakePineTree()
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);

        // Soft dappled shadow
        fill.Color = Color.Argb(92, 20, 28, 18);
        c.DrawOval(new RectF(22f, 54f, 84f, 86f), fill);

        // Textured trunk
        fill.Color = Color.Rgb(102, 70, 44);
        c.DrawRoundRect(new RectF(42f, 54f, 54f, 80f), 3f, 3f, fill);

        // Layered spruce tiers (deep shadow base -> muted pine -> sunlit tip)
        DrawScallopedCrown(c, fill, 48f, 52f, 28f, Color.Rgb(42, 74, 48));
        DrawScallopedCrown(c, fill, 47f, 40f, 22f, Color.Rgb(58, 96, 62));
        DrawScallopedCrown(c, fill, 46f, 29f, 15f, Color.Rgb(84, 124, 78));
        fill.Color = Color.Rgb(118, 152, 98);
        c.DrawCircle(44f, 24f, 6.5f, fill);

        return bmp;
    }

    private static Bitmap BakeOakTree()
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);

        fill.Color = Color.Argb(88, 20, 28, 18);
        c.DrawOval(new RectF(20f, 52f, 84f, 86f), fill);

        fill.Color = Color.Rgb(112, 78, 50);
        c.DrawRoundRect(new RectF(41f, 50f, 55f, 80f), 4f, 4f, fill);

        // Broad irregular leafy canopy clusters
        fill.Color = Color.Rgb(52, 86, 52);
        c.DrawCircle(34f, 48f, 20f, fill);
        c.DrawCircle(62f, 48f, 19f, fill);
        c.DrawCircle(48f, 34f, 22f, fill);

        fill.Color = Color.Rgb(78, 114, 68);
        c.DrawCircle(36f, 42f, 15f, fill);
        c.DrawCircle(58f, 42f, 14f, fill);
        c.DrawCircle(46f, 30f, 16f, fill);

        fill.Color = Color.Rgb(118, 148, 88);
        c.DrawCircle(42f, 26f, 9f, fill);
        c.DrawCircle(56f, 34f, 6.5f, fill);

        return bmp;
    }

    private static void DrawScallopedCrown(Canvas c, Paint fill, float cx, float cy, float radius, Color color)
    {
        fill.Color = color;
        c.DrawCircle(cx, cy, radius * 0.82f, fill);
        for (int i = 0; i < 6; i++)
        {
            float ang = (i / 6.0f) * 6.283f + 0.3f;
            c.DrawCircle(cx + (MathF.Cos(ang) * radius * 0.45f), cy + (MathF.Sin(ang) * radius * 0.38f), radius * 0.52f, fill);
        }
    }

    private static Bitmap BakeBoulder(int variant)
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        // Ground shadow
        fill.Color = Color.Argb(85, 22, 26, 22);
        c.DrawOval(new RectF(18f, 48f, 82f, 82f), fill);

        // Main faceted pale limestone boulder
        using var rock = new Path();
        if (variant == 0)
        {
            rock.MoveTo(20f, 62f);
            rock.LineTo(28f, 32f);
            rock.LineTo(54f, 24f);
            rock.LineTo(76f, 42f);
            rock.LineTo(74f, 68f);
            rock.LineTo(42f, 74f);
            rock.Close();
        }
        else
        {
            rock.MoveTo(22f, 64f);
            rock.LineTo(34f, 28f);
            rock.LineTo(64f, 30f);
            rock.LineTo(78f, 54f);
            rock.LineTo(64f, 74f);
            rock.LineTo(30f, 72f);
            rock.Close();
        }

        fill.Color = Color.Rgb(144, 150, 146);
        c.DrawPath(rock, fill);

        // Sunlit top facet
        using var facet = new Path();
        facet.MoveTo(28f, 34f);
        facet.LineTo(54f, 25f);
        facet.LineTo(66f, 42f);
        facet.LineTo(44f, 48f);
        facet.Close();
        fill.Color = Color.Rgb(186, 192, 186);
        c.DrawPath(facet, fill);

        stroke.Color = Color.Rgb(92, 98, 96);
        stroke.StrokeWidth = 2.0f;
        c.DrawPath(rock, stroke);

        // Small companion stone & moss patch
        fill.Color = Color.Rgb(126, 132, 128);
        c.DrawOval(new RectF(58f, 60f, 80f, 76f), fill);
        fill.Color = Color.Rgb(94, 122, 76);
        c.DrawOval(new RectF(26f, 56f, 42f, 66f), fill);

        return bmp;
    }

    private static Bitmap BakeBerryBush()
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);

        fill.Color = Color.Argb(80, 18, 26, 18);
        c.DrawOval(new RectF(22f, 52f, 78f, 80f), fill);

        DrawScallopedCrown(c, fill, 48f, 52f, 24f, Color.Rgb(52, 90, 54));
        DrawScallopedCrown(c, fill, 46f, 46f, 18f, Color.Rgb(76, 118, 68));

        // Restrained ruby wild berries
        fill.Color = Color.Rgb(192, 56, 72);
        c.DrawCircle(36f, 46f, 3.6f, fill);
        c.DrawCircle(42f, 42f, 3.2f, fill);
        c.DrawCircle(56f, 44f, 3.8f, fill);
        c.DrawCircle(52f, 54f, 3.4f, fill);
        c.DrawCircle(44f, 56f, 3.2f, fill);
        c.DrawCircle(60f, 52f, 3.0f, fill);

        return bmp;
    }

    /// <summary>
    /// Pre-bakes a recognizable miniature human-shaped directional villager sprite (head, hat/hair,
    /// torso tunic, waist belt, swinging arms, striding boots, and role silhouette — NOT a circle!).
    /// </summary>
    private static Bitmap BakeVillagerSprite(int role, bool facingLeft, int frame)
    {
        var bmp = Bitmap.CreateBitmap(VillagerSpritePx, VillagerSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        // Ground shadow
        fill.Color = Color.Argb(96, 18, 22, 16);
        c.DrawOval(new RectF(18f, 49f, 46f, 58f), fill);

        c.Save();
        if (facingLeft)
        {
            c.Scale(-1f, 1f, 32f, 32f);
        }

        // Subtle walking stride & torso bob
        float bob = frame == 0 ? 0f : -1.8f;
        float leftFootDx = frame == 1 ? -4.5f : (frame == 2 ? 4.0f : -1.5f);
        float rightFootDx = frame == 1 ? 4.5f : (frame == 2 ? -4.0f : 1.5f);
        float armSwing = frame == 1 ? 4.0f : (frame == 2 ? -3.5f : 0f);

        // Role palette (restrained warm natural pigments)
        Color tunicColor = role switch
        {
            0 => Color.Rgb(218, 222, 208), // Healer sage-linen smock
            1 => Color.Rgb(186, 114, 72),  // Cook warm terracotta
            2 => Color.Rgb(86, 114, 146),  // Builder dusty indigo
            3 => Color.Rgb(98, 134, 82),   // Farmer muted moss
            4 => Color.Rgb(108, 96, 134),  // Defender slate-plum gambeson
            _ => Color.Rgb(162, 122, 74),  // Gatherer warm ochre
        };
        Color hairColor = role switch
        {
            0 => Color.Rgb(72, 54, 42),
            1 => Color.Rgb(52, 40, 34),
            2 => Color.Rgb(118, 84, 52),
            3 => Color.Rgb(146, 110, 62),
            4 => Color.Rgb(64, 58, 56),
            _ => Color.Rgb(92, 62, 42),
        };

        // 1. Boots & striding legs
        fill.Color = Color.Rgb(68, 50, 36);
        c.DrawRoundRect(new RectF(24f + leftFootDx, 43f, 31f + leftFootDx, 54f), 3f, 3f, fill);
        c.DrawRoundRect(new RectF(33f + rightFootDx, 43f, 40f + rightFootDx, 54f), 3f, 3f, fill);

        // 2. Back arm
        fill.Color = Darken(tunicColor, 0.80f);
        c.DrawRoundRect(new RectF(18f - (armSwing * 0.4f), 28f + bob, 25f - (armSwing * 0.4f), 42f + bob), 3.5f, 3.5f, fill);

        // 3. Shaped human torso & cloak/tunic (tapered shoulders to hem)
        using (var body = new Path())
        {
            body.MoveTo(23f, 26f + bob);
            body.LineTo(41f, 26f + bob);
            body.LineTo(44f, 45f + bob);
            body.LineTo(20f, 45f + bob);
            body.Close();
            fill.Color = tunicColor;
            c.DrawPath(body, fill);
            stroke.Color = Color.Rgb(44, 38, 32);
            stroke.StrokeWidth = 1.6f;
            c.DrawPath(body, stroke);
        }

        // Role torso detail (cook apron / healer cross satchel / builder belt / defender pauldron)
        if (role == 1)
        {
            fill.Color = Color.Rgb(236, 228, 210);
            c.DrawRect(27f, 32f + bob, 39f, 44f + bob, fill);
        }
        else if (role == 0)
        {
            fill.Color = Color.Rgb(186, 68, 62);
            c.DrawRect(31f, 31f + bob, 34f, 39f + bob, fill);
            c.DrawRect(29f, 33.5f + bob, 36f, 36.5f + bob, fill);
        }

        // Leather waist belt
        fill.Color = Color.Rgb(86, 58, 36);
        c.DrawRect(21.5f, 38f + bob, 42.5f, 41.2f + bob, fill);

        // 4. Front arm & hand
        fill.Color = tunicColor;
        c.DrawRoundRect(new RectF(36f + (armSwing * 0.5f), 28f + bob, 44f + (armSwing * 0.5f), 41f + bob), 3.5f, 3.5f, fill);
        fill.Color = Color.Rgb(238, 204, 174);
        c.DrawCircle(40f + (armSwing * 0.6f), 41f + bob, 3.2f, fill);

        // 5. Head & subtle directional eye dot
        fill.Color = Color.Rgb(242, 210, 180);
        c.DrawCircle(32.5f, 19.5f + bob, 7.6f, fill);
        stroke.Color = Color.Rgb(76, 56, 44);
        stroke.StrokeWidth = 1.3f;
        c.DrawCircle(32.5f, 19.5f + bob, 7.6f, stroke);

        // Eye dot indicating clear facing direction
        fill.Color = Color.Rgb(42, 34, 30);
        c.DrawCircle(36.2f, 19.8f + bob, 1.3f, fill);

        // 6. Distinct role headwear / hair silhouette
        if (role == 3)
        {
            // Farmer wide straw sunhat!
            fill.Color = Color.Rgb(218, 188, 118);
            c.DrawOval(new RectF(19f, 11f + bob, 46f, 17.5f + bob), fill);
            c.DrawOval(new RectF(25f, 7.5f + bob, 40f, 15f + bob), fill);
            stroke.Color = Color.Rgb(138, 108, 60);
            stroke.StrokeWidth = 1.3f;
            c.DrawOval(new RectF(19f, 11f + bob, 46f, 17.5f + bob), stroke);
        }
        else if (role == 0)
        {
            // Healer linen kerchief
            fill.Color = Color.Rgb(236, 234, 224);
            c.DrawArc(new RectF(24f, 10.5f + bob, 41f, 24f + bob), 185f, 170f, true, fill);
        }
        else if (role == 4)
        {
            // Defender kettle cap
            fill.Color = Color.Rgb(118, 126, 134);
            c.DrawArc(new RectF(23.5f, 10f + bob, 41.5f, 23f + bob), 185f, 175f, true, fill);
            c.DrawRect(22f, 15.5f + bob, 43f, 17.8f + bob, fill);
        }
        else
        {
            // Sculpted hair cap
            fill.Color = hairColor;
            c.DrawArc(new RectF(24.5f, 11.2f + bob, 40.5f, 25f + bob), 175f, 185f, true, fill);
        }

        c.Restore();
        return bmp;
    }

    private static Bitmap BakeRaiderSprite(bool facingLeft, int frame)
    {
        var bmp = Bitmap.CreateBitmap(VillagerSpritePx, VillagerSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        fill.Color = Color.Argb(105, 22, 16, 16);
        c.DrawOval(new RectF(18f, 49f, 46f, 58f), fill);

        c.Save();
        if (facingLeft)
        {
            c.Scale(-1f, 1f, 32f, 32f);
        }

        float bob = frame == 0 ? 0f : -2.0f;
        float stride = frame == 0 ? 3.5f : -3.5f;

        // Boots
        fill.Color = Color.Rgb(42, 34, 34);
        c.DrawRoundRect(new RectF(24f - stride, 43f, 31f - stride, 54f), 3f, 3f, fill);
        c.DrawRoundRect(new RectF(33f + stride, 43f, 40f + stride, 54f), 3f, 3f, fill);

        // Dark crimson/charcoal raider cloak
        using (var cloak = new Path())
        {
            cloak.MoveTo(22f, 25f + bob);
            cloak.LineTo(42f, 25f + bob);
            cloak.LineTo(45f, 46f + bob);
            cloak.LineTo(19f, 46f + bob);
            cloak.Close();
            fill.Color = Color.Rgb(142, 44, 46);
            c.DrawPath(cloak, fill);
            stroke.Color = Color.Rgb(46, 22, 22);
            stroke.StrokeWidth = 1.8f;
            c.DrawPath(cloak, stroke);
        }

        // Hooded head
        fill.Color = Color.Rgb(224, 192, 166);
        c.DrawCircle(32.5f, 19.5f + bob, 7.2f, fill);
        fill.Color = Color.Rgb(84, 32, 34);
        c.DrawArc(new RectF(23.5f, 10f + bob, 41.5f, 25f + bob), 170f, 195f, true, fill);

        // Wooden spear & iron buckler silhouette
        stroke.Color = Color.Rgb(98, 72, 48);
        stroke.StrokeWidth = 2.6f;
        c.DrawLine(38f, 42f + bob, 54f, 14f + bob, stroke);
        fill.Color = Color.Rgb(196, 202, 208);
        c.DrawCircle(54f, 14f + bob, 3.4f, fill);

        fill.Color = Color.Rgb(96, 100, 106);
        c.DrawCircle(25f, 36f + bob, 6.5f, fill);
        stroke.Color = Color.Rgb(176, 182, 188);
        stroke.StrokeWidth = 1.6f;
        c.DrawCircle(25f, 36f + bob, 6.5f, stroke);

        c.Restore();
        return bmp;
    }

    private static void DrawSoftRadialPatch(Canvas canvas, Paint fill, float cx, float cy, float radius, Color centerColor)
    {
        Color transparentEdge = Color.Argb(0, centerColor.R, centerColor.G, centerColor.B);
        using var grad = new RadialGradient(cx, cy, radius, centerColor, transparentEdge, Shader.TileMode.Clamp!);
        fill.SetShader(grad);
        canvas.DrawCircle(cx, cy, radius, fill);
        fill.SetShader(null);
    }

    private static Color Darken(Color src, float factor) =>
        Color.Rgb(
            Math.Clamp((int)(src.R * factor), 0, 255),
            Math.Clamp((int)(src.G * factor), 0, 255),
            Math.Clamp((int)(src.B * factor), 0, 255));

    private static uint Hash2D(int x, int y, int seed)
    {
        uint h = unchecked((uint)(x * 374761393 + y * 668265263 + seed * 1442695041));
        h = (h ^ (h >> 13)) * 1274126177U;
        return h ^ (h >> 16);
    }

    public void Dispose()
    {
        _worldMapBitmap?.Recycle();
        _worldMapBitmap?.Dispose();
        StockpileSprite.Dispose();
        HearthSprite.Dispose();
        CabinSprite.Dispose();
        MedicalTentSprite.Dispose();
        WatchtowerSprite.Dispose();
        PineTreeSprite.Dispose();
        OakTreeSprite.Dispose();
        BoulderSpriteA.Dispose();
        BoulderSpriteB.Dispose();
        BerryBushSprite.Dispose();
        for (int i = 0; i < BlueprintStages.Length; i++) BlueprintStages[i].Dispose();
        for (int i = 0; i < CropStages.Length; i++) CropStages[i].Dispose();
        for (int r = 0; r < 6; r++)
            for (int f = 0; f < 2; f++)
                for (int k = 0; k < 3; k++)
                    _villagers[r, f, k].Dispose();
        for (int f = 0; f < 2; f++)
            for (int k = 0; k < 2; k++)
                _raiders[f, k].Dispose();
    }
}
