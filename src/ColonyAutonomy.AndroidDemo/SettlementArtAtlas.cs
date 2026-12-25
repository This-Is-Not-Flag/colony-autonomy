using System;
using System.Collections.Generic;
using Android.Graphics;
using ColonyAutonomy.Simulation2D;

namespace ColonyAutonomy.AndroidDemo;

/// <summary>
/// Original clean-room procedural miniature valley art atlas generated in memory at startup
/// (zero proprietary assets, zero binary blobs in Git, zero per-frame Shader/Path allocations).
/// Supports 8 readable terrain/access roles, depleted vs. regrowing resource visuals, 4 crop stages,
/// 6 recognizable architecture silhouettes with 3 progress-linked build stages, and 6 distinct layered
/// directional pioneer sprites.
/// </summary>
public sealed class SettlementArtAtlas : IDisposable
{
    public const int TerrainTilePx = 32;
    public const int StructureSpritePx = 96;
    public const int CropSpritePx = 64;
    public const int VillagerSpritePx = 64;

    private Bitmap? _worldMapBitmap;
    private int _cachedSeed = int.MinValue;
    private int _cachedLayoutVersion = -1;
    private int _cachedW;
    private int _cachedH;
    private bool _disposed;

    public Bitmap StockpileSprite { get; }
    public Bitmap HearthSprite { get; }
    public Bitmap CabinSprite { get; }
    public Bitmap MedicalTentSprite { get; }
    public Bitmap WatchtowerSprite { get; }
    public Bitmap[] BlueprintStages { get; }
    public Bitmap[] CropStages { get; }
    public Bitmap PineTreeSprite { get; }
    public Bitmap OakTreeSprite { get; }
    public Bitmap TreeStumpSprite { get; }
    public Bitmap SaplingSprite { get; }
    public Bitmap BoulderSpriteA { get; }
    public Bitmap BoulderSpriteB { get; }
    public Bitmap DepletedQuarrySprite { get; }
    public Bitmap BerryBushSprite { get; }
    public Bitmap PickedBerryBushSprite { get; }

    // Villager directional miniature sprites: [role 0..5, facing 0=Right/1=Left, frame 0=Idle/1=StepA/2=StepB]
    private readonly Bitmap[,,] _villagers = new Bitmap[6, 2, 3];
    private readonly Bitmap[,] _raiders = new Bitmap[2, 2];

    public SettlementArtAtlas()
    {
        StockpileSprite = BakeStockpileDepot();
        HearthSprite = BakeHearthKitchen();
        CabinSprite = BakeShelterCabin();
        MedicalTentSprite = BakeMedicalTent();
        WatchtowerSprite = BakeWatchtower();

        BlueprintStages = [BakeBlueprintStage(0), BakeBlueprintStage(1), BakeBlueprintStage(2)];
        CropStages = [BakeCropStage(0), BakeCropStage(1), BakeCropStage(2), BakeCropStage(3)];

        PineTreeSprite = BakePineTree();
        OakTreeSprite = BakeOakTree();
        TreeStumpSprite = BakeTreeStump(withSapling: false);
        SaplingSprite = BakeTreeStump(withSapling: true);
        BoulderSpriteA = BakeBoulder(variant: 0);
        BoulderSpriteB = BakeBoulder(variant: 1);
        DepletedQuarrySprite = BakeDepletedQuarry();
        BerryBushSprite = BakeBerryBush(hasBerries: true);
        PickedBerryBushSprite = BakeBerryBush(hasBerries: false);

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
        // ARGB_8888 eliminates RGB565 banding halos observed in v0.2 screenshots (~9 MB for 48x40 @ 48px)
        _worldMapBitmap = Bitmap.CreateBitmap(bmpW, bmpH, Bitmap.Config.Argb8888!);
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

        // 1. Warm muted sunlit valley meadow gradient (clean watercolor wash, zero spotty rings)
        using (var bgShader = new LinearGradient(
            0f, 0f, w, h,
            Color.Rgb(112, 134, 92),
            Color.Rgb(84, 108, 74),
            Shader.TileMode.Clamp!))
        {
            fill.SetShader(bgShader);
            canvas.DrawRect(0f, 0f, w, h, fill);
            fill.SetShader(null);
        }

        // 2. Silky painterly biome tint layer: paint 1px-per-tile biome map & bilinear-upscale (ZERO rings, ZERO fish-scales, <2ms!)
        var scratchRect = new RectF();
        using (var biomeBmp = Bitmap.CreateBitmap(world.MapWidth, world.MapHeight, Bitmap.Config.Argb8888!))
        {
            int[] pixels = new int[world.MapWidth * world.MapHeight];
            for (int ty = 0; ty < world.MapHeight; ty++)
            {
                for (int tx = 0; tx < world.MapWidth; tx++)
                {
                    TerrainKind terrain = world.GetTerrain(tx, ty);
                    uint hash = Hash2D(tx, ty, world.Seed);
                    int idx = (ty * world.MapWidth) + tx;
                    if (terrain == TerrainKind.TimberGlade)
                    {
                        int v = (int)(hash & 15U);
                        pixels[idx] = Color.Argb(108 + v, 40, 64, 40).ToArgb();
                    }
                    else if (terrain == TerrainKind.StoneRidge)
                    {
                        int v = (int)(hash & 15U);
                        pixels[idx] = Color.Argb(160 + v, 126, 130, 124).ToArgb();
                    }
                    else if (terrain == TerrainKind.FertileSoil)
                    {
                        pixels[idx] = Color.Argb(74, 72, 108, 58).ToArgb();
                    }
                    else if (terrain == TerrainKind.Meadow)
                    {
                        // Very subtle warm sunlit variation across meadow tiles (bilinear smoothed -> zero circles!)
                        int alpha = (hash & 7U) == 0U ? 30 : ((hash & 7U) == 1U ? 16 : 0);
                        pixels[idx] = alpha > 0 ? Color.Argb(alpha, 154, 170, 108).ToArgb() : 0;
                    }
                }
            }

            biomeBmp.SetPixels(pixels, 0, world.MapWidth, 0, 0, world.MapWidth, world.MapHeight);
            using var smoothPaint = new Paint(PaintFlags.FilterBitmap | PaintFlags.AntiAlias);
            canvas.DrawBitmap(biomeBmp, new Rect(0, 0, world.MapWidth, world.MapHeight), new RectF(0f, 0f, w, h), smoothPaint);
        }

        // Subtle stone shelf slabs on StoneRidge (reusing scratchRect, zero circular rings)
        for (int ty = 0; ty < world.MapHeight; ty++)
        {
            for (int tx = 0; tx < world.MapWidth; tx++)
            {
                if (world.GetTerrain(tx, ty) != TerrainKind.StoneRidge) continue;
                uint hash = Hash2D(tx, ty, world.Seed);
                if ((hash & 3U) != 0U) continue;
                float cx = (tx + 0.5f) * t;
                float cy = (ty + 0.5f) * t;
                fill.Color = Color.Argb(86, 162, 166, 158);
                scratchRect.Set(cx - (t * 0.34f), cy - (t * 0.18f), cx + (t * 0.30f), cy + (t * 0.20f));
                canvas.DrawOval(scratchRect, fill);
            }
        }

        // 3. Tidy tilled soil bed & wooden corner fence strictly around planted CropPlots (zero empty mud box!)
        int cropMinX = int.MaxValue;
        int cropMinY = int.MaxValue;
        int cropMaxX = int.MinValue;
        int cropMaxY = int.MinValue;
        IReadOnlyList<Structure2D> structures = world.Structures;
        for (int i = 0; i < structures.Count; i++)
        {
            Structure2D s = structures[i];
            if (s.Kind != StructureKind.CropPlot) continue;
            if (s.TileX < cropMinX) cropMinX = s.TileX;
            if (s.TileY < cropMinY) cropMinY = s.TileY;
            if (s.TileX > cropMaxX) cropMaxX = s.TileX;
            if (s.TileY > cropMaxY) cropMaxY = s.TileY;
        }

        if (cropMinX <= cropMaxX)
        {
            var gardenOuter = new RectF((cropMinX - 0.30f) * t, (cropMinY - 0.30f) * t, (cropMaxX + 1.30f) * t, (cropMaxY + 1.30f) * t);
            fill.Color = Color.Rgb(110, 92, 66);
            canvas.DrawRoundRect(gardenOuter, t * 0.35f, t * 0.35f, fill);

            var gardenSoil = new RectF((cropMinX - 0.14f) * t, (cropMinY - 0.14f) * t, (cropMaxX + 1.14f) * t, (cropMaxY + 1.14f) * t);
            fill.Color = Color.Rgb(94, 72, 48);
            canvas.DrawRoundRect(gardenSoil, t * 0.25f, t * 0.25f, fill);

            stroke.Color = Color.Rgb(142, 112, 76);
            stroke.StrokeWidth = Math.Max(1.8f, t * 0.075f);
            canvas.DrawRoundRect(gardenOuter, t * 0.35f, t * 0.35f, stroke);

            fill.Color = Color.Rgb(118, 86, 54);
            float postR = Math.Max(2.2f, t * 0.09f);
            for (int fx = cropMinX; fx <= cropMaxX + 1; fx++)
            {
                canvas.DrawCircle(fx * t, (cropMinY - 0.30f) * t, postR, fill);
                canvas.DrawCircle(fx * t, (cropMaxY + 1.30f) * t, postR, fill);
            }
        }

        // 4. Seamless Unified Courtyard Plaza & Continuous Opaque Village Footpaths (ZERO overlapping bubble circles!)
        int weMinX = int.MaxValue;
        int weMinY = int.MaxValue;
        int weMaxX = int.MinValue;
        int weMaxY = int.MinValue;
        for (int ty = 0; ty < world.MapHeight; ty++)
        {
            for (int tx = 0; tx < world.MapWidth; tx++)
            {
                if (world.GetTerrain(tx, ty) == TerrainKind.WorkedEarth)
                {
                    if (tx < weMinX) weMinX = tx;
                    if (ty < weMinY) weMinY = ty;
                    if (tx > weMaxX) weMaxX = tx;
                    if (ty > weMaxY) weMaxY = ty;
                }
            }
        }

        using var roadPath = new Path();
        for (int ty = 0; ty < world.MapHeight; ty++)
        {
            for (int tx = 0; tx < world.MapWidth; tx++)
            {
                if (world.GetTerrain(tx, ty) != TerrainKind.WornPath) continue;
                float cx = (tx + 0.5f) * t;
                float cy = (ty + 0.5f) * t;
                bool linked = false;

                // Connect smoothly to orthogonal & diagonal WornPath/WorkedEarth neighbors
                int[,] dirs = { { 1, 0 }, { 0, 1 }, { 1, 1 }, { -1, 1 }, { -1, 0 }, { 0, -1 } };
                for (int d = 0; d < 4; d++)
                {
                    int nx = tx + dirs[d, 0];
                    int ny = ty + dirs[d, 1];
                    TerrainKind nt = world.GetTerrain(nx, ny);
                    if (nt is TerrainKind.WornPath or TerrainKind.WorkedEarth or TerrainKind.ShallowFord)
                    {
                        roadPath.MoveTo(cx, cy);
                        roadPath.LineTo((nx + 0.5f) * t, (ny + 0.5f) * t);
                        linked = true;
                    }
                }

                // Also bridge back into WorkedEarth on left/top edges
                for (int d = 4; d < 6; d++)
                {
                    int nx = tx + dirs[d, 0];
                    int ny = ty + dirs[d, 1];
                    if (world.GetTerrain(nx, ny) == TerrainKind.WorkedEarth)
                    {
                        roadPath.MoveTo(cx, cy);
                        roadPath.LineTo((nx + 0.5f) * t, (ny + 0.5f) * t);
                        linked = true;
                    }
                }

                if (!linked)
                {
                    roadPath.MoveTo(cx, cy);
                    roadPath.LineTo(cx + 0.5f, cy);
                }
            }
        }

        stroke.StrokeCap = Paint.Cap.Round;
        stroke.StrokeJoin = Paint.Join.Round;

        // Pass 1: Continuous warm earthy verge (both courtyard + connecting lanes)
        if (weMinX <= weMaxX)
        {
            fill.Color = Color.Rgb(124, 112, 82);
            canvas.DrawRoundRect(
                new RectF((weMinX - 0.16f) * t, (weMinY - 0.16f) * t, (weMaxX + 1.16f) * t, (weMaxY + 1.16f) * t),
                t * 0.72f, t * 0.72f, fill);
        }

        stroke.Color = Color.Rgb(124, 112, 82);
        stroke.StrokeWidth = t * 0.94f;
        canvas.DrawPath(roadPath, stroke);

        // Pass 2: Smooth sunlit ochre village earth surface (seamless across plaza + footpaths!)
        if (weMinX <= weMaxX)
        {
            fill.Color = Color.Rgb(156, 140, 106);
            canvas.DrawRoundRect(
                new RectF((weMinX + 0.04f) * t, (weMinY + 0.04f) * t, (weMaxX + 0.96f) * t, (weMaxY + 0.96f) * t),
                t * 0.58f, t * 0.58f, fill);
        }

        stroke.Color = Color.Rgb(156, 140, 106);
        stroke.StrokeWidth = t * 0.62f;
        canvas.DrawPath(roadPath, stroke);

        // Pass 3: Subtle hand-painted earth pebbles & warm center tread speckles
        for (int ty = 0; ty < world.MapHeight; ty++)
        {
            for (int tx = 0; tx < world.MapWidth; tx++)
            {
                TerrainKind terrain = world.GetTerrain(tx, ty);
                if (terrain is not (TerrainKind.WorkedEarth or TerrainKind.WornPath)) continue;
                uint hsh = Hash2D(tx * 7 + 13, ty * 11 + 5, world.Seed);
                float px = (tx + 0.22f + ((hsh & 31U) / 56.0f)) * t;
                float py = (ty + 0.22f + (((hsh >> 5) & 31U) / 56.0f)) * t;
                fill.Color = (hsh & 1U) == 0U ? Color.Argb(90, 188, 174, 138) : Color.Argb(75, 110, 96, 70);
                canvas.DrawCircle(px, py, Math.Max(1.4f, t * 0.06f), fill);
            }
        }

        // Subtle dirt stepping pad under each built non-crop structure outside the central courtyard
        for (int i = 0; i < structures.Count; i++)
        {
            Structure2D s = structures[i];
            if (s.Kind == StructureKind.CropPlot) continue;
            if (world.GetTerrain(s.TileX, s.TileY) is TerrainKind.WorkedEarth or TerrainKind.WornPath) continue;
            float sx = (s.TileX + 0.5f) * t;
            float sy = (s.TileY + 0.5f) * t;
            fill.Color = Color.Argb(s.IsBlueprint ? 64 : 118, 146, 130, 96);
            canvas.DrawOval(new RectF(sx - (t * 0.66f), sy - (t * 0.44f), sx + (t * 0.66f), sy + (t * 0.58f)), fill);
        }

        // 5. Dynamic Meandering Valley Creek + Stepping-Stone Shallow Ford
        using var riverPath = new Path();
        for (int y = -1; y <= world.MapHeight + 1; y++)
        {
            int cyClamped = Math.Clamp(y, 0, world.MapHeight - 1);
            float rx = (world.GetCreekCenterTileX(cyClamped) + 0.5f) * t;
            float ry = (y + 0.5f) * t;
            if (y == -1) riverPath.MoveTo(rx, ry);
            else riverPath.LineTo(rx, ry);
        }

        stroke.StrokeCap = Paint.Cap.Round;
        stroke.StrokeJoin = Paint.Join.Round;

        stroke.Color = Color.Rgb(166, 154, 124);
        stroke.StrokeWidth = t * 3.15f;
        canvas.DrawPath(riverPath, stroke);

        stroke.Color = Color.Rgb(126, 124, 96);
        stroke.StrokeWidth = t * 2.68f;
        canvas.DrawPath(riverPath, stroke);

        stroke.Color = Color.Rgb(76, 136, 148);
        stroke.StrokeWidth = t * 2.26f;
        canvas.DrawPath(riverPath, stroke);

        stroke.Color = Color.Rgb(52, 102, 122);
        stroke.StrokeWidth = t * 1.48f;
        canvas.DrawPath(riverPath, stroke);

        // Stepping-stone shallow ford + CliffWall obstacle rendering
        for (int ty = 0; ty < world.MapHeight; ty++)
        {
            for (int tx = 0; tx < world.MapWidth; tx++)
            {
                TerrainKind terrain = world.GetTerrain(tx, ty);
                float px = tx * t;
                float py = ty * t;

                if (terrain == TerrainKind.ShallowFord)
                {
                    // Subtle shallow gravel tint (strictly inside the tile — zero overlapping soap-bubble rings!)
                    fill.Color = Color.Argb(54, 152, 166, 146);
                    scratchRect.Set(px + (t * 0.04f), py + (t * 0.06f), px + (t * 0.96f), py + (t * 0.94f));
                    canvas.DrawRoundRect(scratchRect, t * 0.28f, t * 0.28f, fill);

                    // Soft wet stone shadows + natural flat stepping stones
                    fill.Color = Color.Argb(92, 34, 66, 78);
                    scratchRect.Set(px + (t * 0.14f), py + (t * 0.20f), px + (t * 0.52f), py + (t * 0.46f));
                    canvas.DrawOval(scratchRect, fill);
                    scratchRect.Set(px + (t * 0.48f), py + (t * 0.54f), px + (t * 0.88f), py + (t * 0.82f));
                    canvas.DrawOval(scratchRect, fill);

                    fill.Color = Color.Rgb(182, 172, 146);
                    scratchRect.Set(px + (t * 0.14f), py + (t * 0.16f), px + (t * 0.50f), py + (t * 0.42f));
                    canvas.DrawOval(scratchRect, fill);
                    scratchRect.Set(px + (t * 0.48f), py + (t * 0.50f), px + (t * 0.86f), py + (t * 0.78f));
                    canvas.DrawOval(scratchRect, fill);
                    fill.Color = Color.Rgb(154, 146, 126);
                    scratchRect.Set(px + (t * 0.20f), py + (t * 0.60f), px + (t * 0.42f), py + (t * 0.80f));
                    canvas.DrawOval(scratchRect, fill);
                }
                else if (terrain == TerrainKind.CliffWall)
                {
                    fill.Color = Color.Rgb(76, 80, 82);
                    scratchRect.Set(px + 1.5f, py + 1.5f, px + t - 1.5f, py + t - 1.5f);
                    canvas.DrawRoundRect(scratchRect, 4f, 4f, fill);
                    fill.Color = Color.Rgb(116, 120, 118);
                    scratchRect.Set(px + 4f, py + 3f, px + t - 5f, py + (t * 0.58f));
                    canvas.DrawRoundRect(scratchRect, 3f, 3f, fill);
                    stroke.Color = Color.Rgb(46, 50, 52);
                    stroke.StrokeWidth = 1.5f;
                    scratchRect.Set(px + 1.5f, py + 1.5f, px + t - 1.5f, py + t - 1.5f);
                    canvas.DrawRoundRect(scratchRect, 4f, 4f, stroke);
                }
            }
        }

        // Natural sparse riverbank pebbles & reed tufts on BOTH banks with Hash2D jitter (zero polka-dot chain!)
        for (int y = 0; y < world.MapHeight; y++)
        {
            int cTile = world.GetCreekCenterTileX(y);
            if (world.GetTerrain(cTile, y) == TerrainKind.ShallowFord) continue;
            uint rh = Hash2D(cTile * 13 + 3, y * 17 + 9, world.Seed);
            float cx = (cTile + 0.5f) * t;
            float cy = (y + 0.5f) * t;
            if ((rh & 3U) == 0U)
            {
                float side = ((rh & 4U) == 0U) ? -1.0f : 1.0f;
                float jx = side * t * (1.28f + (((rh >> 3) & 7U) * 0.04f));
                float jy = (((rh >> 6) & 7U) - 3.5f) * 2.2f;
                fill.Color = Color.Rgb(186, 178, 152);
                canvas.DrawCircle(cx + jx, cy + jy, 2.8f + ((rh >> 9) & 1U), fill);
            }

            if ((rh & 7U) == 3U || (rh & 7U) == 6U)
            {
                float side = ((rh & 8U) == 0U) ? -1.0f : 1.0f;
                float rx = cx + (side * t * (1.44f + (((rh >> 4) & 3U) * 0.05f)));
                fill.Color = Color.Argb(185, 62, 96, 54);
                canvas.DrawCircle(rx, cy - 2f, 3.8f, fill);
                canvas.DrawCircle(rx + (side * 3.5f), cy + 2f, 3.0f, fill);
            }
        }

        // 6. Delicate grass tufts & tiny meadow wildflowers for rich illustrated miniature scale
        stroke.StrokeWidth = 1.6f;
        for (int ty = 0; ty < world.MapHeight; ty++)
        {
            for (int tx = 0; tx < world.MapWidth; tx++)
            {
                TerrainKind terrain = world.GetTerrain(tx, ty);
                if (terrain is not (TerrainKind.Meadow or TerrainKind.TimberGlade)) continue;

                uint hsh = Hash2D(tx * 3 + 7, ty * 5 + 11, world.Seed);
                float gx = (tx + 0.2f + ((hsh & 31U) / 50.0f)) * t;
                float gy = (ty + 0.2f + (((hsh >> 5) & 31U) / 50.0f)) * t;

                if ((hsh & 3U) == 0U)
                {
                    stroke.Color = Color.Argb(110, 58, 82, 48);
                    canvas.DrawLine(gx, gy, gx - 3f, gy - 6f, stroke);
                    canvas.DrawLine(gx, gy, gx + 1f, gy - 7f, stroke);
                    canvas.DrawLine(gx, gy, gx + 4f, gy - 5f, stroke);
                }
                else if ((hsh & 15U) == 5U && terrain == TerrainKind.Meadow)
                {
                    fill.Color = (hsh & 16U) == 0U ? Color.Argb(165, 240, 232, 184) : Color.Argb(150, 228, 190, 104);
                    canvas.DrawCircle(gx, gy, 2.3f, fill);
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

        fill.Color = Color.Argb(92, 20, 26, 18);
        c.DrawRoundRect(new RectF(14f, 24f, 88f, 88f), 10f, 10f, fill);

        fill.Color = Color.Rgb(152, 156, 148);
        c.DrawRoundRect(new RectF(12f, 44f, 82f, 84f), 6f, 6f, fill);
        fill.Color = Color.Rgb(178, 176, 164);
        c.DrawRoundRect(new RectF(50f, 78f, 68f, 88f), 3f, 3f, fill);

        fill.Color = Color.Rgb(146, 104, 68);
        c.DrawRect(15f, 44f, 79f, 81f, fill);
        stroke.Color = Color.Rgb(102, 70, 44);
        stroke.StrokeWidth = 1.6f;
        for (float ly = 52f; ly <= 76f; ly += 6f) c.DrawLine(15f, ly, 79f, ly, stroke);

        fill.Color = Color.Rgb(118, 80, 50);
        c.DrawRect(12f, 46f, 18f, 80f, fill);
        c.DrawRect(76f, 46f, 82f, 80f, fill);

        fill.Color = Color.Rgb(84, 54, 34);
        c.DrawRoundRect(new RectF(51f, 56f, 67f, 81f), 4f, 4f, fill);
        stroke.Color = Color.Rgb(126, 86, 54);
        stroke.StrokeWidth = 2.0f;
        c.DrawRoundRect(new RectF(51f, 56f, 67f, 81f), 4f, 4f, stroke);
        fill.Color = Color.Rgb(226, 188, 102);
        c.DrawCircle(63f, 69f, 1.8f, fill);

        fill.Color = Color.Rgb(246, 206, 114);
        c.DrawRoundRect(new RectF(23f, 55f, 41f, 70f), 2.5f, 2.5f, fill);
        stroke.Color = Color.Rgb(96, 64, 38);
        stroke.StrokeWidth = 2.0f;
        c.DrawRoundRect(new RectF(23f, 55f, 41f, 70f), 2.5f, 2.5f, stroke);
        c.DrawLine(32f, 55f, 32f, 70f, stroke);
        c.DrawLine(23f, 62.5f, 41f, 62.5f, stroke);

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

        stroke.Color = Color.Argb(85, 76, 36, 22);
        stroke.StrokeWidth = 1.6f;
        for (float ry = 22f; ry <= 44f; ry += 7f)
        {
            float half = ((ry - 10f) / 38f) * 38f;
            c.DrawLine(47f - half, ry, 47f + half, ry, stroke);
        }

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

        fill.Color = Color.Argb(135, 134, 112, 82);
        c.DrawRoundRect(new RectF(12f, 16f, 84f, 84f), 8f, 8f, fill);

        stroke.Color = Color.Argb(215, 238, 220, 168);
        stroke.StrokeWidth = 2.2f;
        stroke.SetPathEffect(new DashPathEffect([7f, 5f], 0f));
        c.DrawRoundRect(new RectF(14f, 18f, 82f, 82f), 5f, 5f, stroke);
        stroke.SetPathEffect(null);

        fill.Color = Color.Rgb(124, 86, 52);
        c.DrawCircle(15f, 19f, 4.5f, fill);
        c.DrawCircle(81f, 19f, 4.5f, fill);
        c.DrawCircle(15f, 81f, 4.5f, fill);
        c.DrawCircle(81f, 81f, 4.5f, fill);

        if (stage == 0)
        {
            fill.Color = Color.Rgb(166, 170, 162);
            c.DrawRoundRect(new RectF(20f, 60f, 36f, 74f), 3f, 3f, fill);
            c.DrawRoundRect(new RectF(39f, 64f, 54f, 75f), 3f, 3f, fill);
            fill.Color = Color.Rgb(180, 134, 84);
            c.DrawRect(24f, 30f, 72f, 37f, fill);
            c.DrawRect(26f, 39f, 70f, 46f, fill);
        }
        else if (stage == 1)
        {
            fill.Color = Color.Rgb(156, 114, 72);
            c.DrawRect(18f, 48f, 78f, 78f, fill);
            stroke.Color = Color.Rgb(104, 72, 44);
            stroke.StrokeWidth = 2.4f;
            c.DrawRect(18f, 48f, 78f, 78f, stroke);
            c.DrawLine(18f, 63f, 78f, 63f, stroke);
            fill.Color = Color.Rgb(192, 148, 96);
            c.DrawRect(16f, 26f, 22f, 78f, fill);
            c.DrawRect(74f, 26f, 80f, 78f, fill);
            c.DrawRect(45f, 22f, 51f, 78f, fill);
        }
        else
        {
            fill.Color = Color.Rgb(148, 106, 68);
            c.DrawRect(16f, 44f, 80f, 80f, fill);
            stroke.Color = Color.Rgb(186, 142, 92);
            stroke.StrokeWidth = 3.2f;
            for (float x = 22f; x <= 74f; x += 13f) c.DrawLine(48f, 14f, x, 46f, stroke);

            stroke.Color = Color.Rgb(118, 82, 48);
            stroke.StrokeWidth = 2.4f;
            c.DrawLine(14f, 46f, 82f, 46f, stroke);
            c.DrawLine(62f, 48f, 66f, 82f, stroke);
            c.DrawLine(71f, 48f, 75f, 82f, stroke);
            for (float r = 54f; r <= 76f; r += 7f) c.DrawLine(63f, r, 73f, r, stroke);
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

        fill.Color = Color.Argb(190, 134, 130, 118);
        c.DrawCircle(48f, 50f, 38f, fill);
        stroke.Color = Color.Rgb(98, 94, 86);
        stroke.StrokeWidth = 2.2f;
        c.DrawCircle(48f, 50f, 38f, stroke);

        fill.Color = Color.Rgb(138, 92, 54);
        c.DrawRoundRect(new RectF(10f, 58f, 30f, 76f), 4f, 4f, fill);
        fill.Color = Color.Rgb(184, 138, 90);
        c.DrawCircle(15f, 64f, 3.5f, fill);
        c.DrawCircle(23f, 64f, 3.5f, fill);
        c.DrawCircle(19f, 70f, 3.5f, fill);

        fill.Color = Color.Rgb(152, 112, 72);
        c.DrawRoundRect(new RectF(68f, 34f, 86f, 66f), 4f, 4f, fill);
        stroke.Color = Color.Rgb(96, 68, 42);
        stroke.StrokeWidth = 1.8f;
        c.DrawRoundRect(new RectF(68f, 34f, 86f, 66f), 4f, 4f, stroke);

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

        fill.Color = Color.Rgb(64, 52, 46);
        c.DrawCircle(48f, 50f, 16f, fill);
        fill.Color = Color.Rgb(218, 92, 34);
        c.DrawCircle(48f, 50f, 10f, fill);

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

        fill.Color = Color.Argb(85, 22, 26, 18);
        c.DrawRoundRect(new RectF(11f, 17f, 89f, 88f), 8f, 8f, fill);

        fill.Color = Color.Rgb(142, 110, 76);
        c.DrawRoundRect(new RectF(9f, 14f, 86f, 84f), 6f, 6f, fill);
        stroke.Color = Color.Rgb(98, 72, 46);
        stroke.StrokeWidth = 1.6f;
        for (float px = 18f; px <= 78f; px += 9f) c.DrawLine(px, 15f, px, 83f, stroke);

        stroke.StrokeWidth = 2.4f;
        c.DrawRoundRect(new RectF(9f, 14f, 86f, 84f), 6f, 6f, stroke);

        fill.Color = Color.Rgb(126, 82, 46);
        c.DrawRoundRect(new RectF(15f, 46f, 43f, 76f), 4f, 4f, fill);
        fill.Color = Color.Rgb(186, 142, 92);
        for (float ly = 51f; ly <= 71f; ly += 8f)
        {
            c.DrawLine(17f, ly, 41f, ly, stroke);
            c.DrawCircle(18f, ly, 3.0f, fill);
        }

        // Supply crate with diagonal wooden cross-brace + storage barrel (replaces ambiguous 2x2 window-like grid!)
        fill.Color = Color.Rgb(176, 134, 82);
        c.DrawRoundRect(new RectF(48f, 48f, 70f, 74f), 3f, 3f, fill);
        stroke.Color = Color.Rgb(108, 76, 44);
        stroke.StrokeWidth = 1.8f;
        c.DrawRoundRect(new RectF(48f, 48f, 70f, 74f), 3f, 3f, stroke);
        c.DrawLine(50f, 50f, 68f, 72f, stroke);
        c.DrawLine(68f, 50f, 50f, 72f, stroke);

        // Round supply barrel beside crate
        fill.Color = Color.Rgb(138, 98, 60);
        c.DrawCircle(77f, 65f, 8.0f, fill);
        stroke.Color = Color.Rgb(84, 62, 42);
        stroke.StrokeWidth = 1.6f;
        c.DrawCircle(77f, 65f, 8.0f, stroke);
        fill.Color = Color.Rgb(170, 128, 82);
        c.DrawCircle(77f, 65f, 4.6f, fill);

        fill.Color = Color.Rgb(218, 206, 176);
        c.DrawRoundRect(new RectF(11f, 12f, 84f, 42f), 5f, 5f, fill);
        fill.Color = Color.Rgb(194, 180, 148);
        c.DrawRect(11f, 28f, 84f, 42f, fill);
        stroke.Color = Color.Rgb(124, 108, 82);
        stroke.StrokeWidth = 2.2f;
        c.DrawRoundRect(new RectF(11f, 12f, 84f, 42f), 5f, 5f, stroke);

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

        fill.Color = Color.Argb(85, 20, 26, 18);
        c.DrawOval(new RectF(12f, 24f, 88f, 86f), fill);

        stroke.Color = Color.Rgb(142, 126, 98);
        stroke.StrokeWidth = 1.8f;
        c.DrawLine(18f, 24f, 8f, 16f, stroke);
        c.DrawLine(78f, 24f, 88f, 16f, stroke);
        c.DrawLine(18f, 76f, 8f, 84f, stroke);
        c.DrawLine(78f, 76f, 88f, 84f, stroke);

        fill.Color = Color.Rgb(234, 228, 210);
        c.DrawRoundRect(new RectF(15f, 18f, 48f, 78f), 7f, 7f, fill);
        fill.Color = Color.Rgb(208, 200, 178);
        c.DrawRoundRect(new RectF(46f, 18f, 81f, 78f), 7f, 7f, fill);

        stroke.Color = Color.Rgb(126, 108, 86);
        stroke.StrokeWidth = 2.4f;
        c.DrawRoundRect(new RectF(15f, 18f, 81f, 78f), 7f, 7f, stroke);
        stroke.Color = Color.Rgb(118, 84, 52);
        stroke.StrokeWidth = 3.2f;
        c.DrawLine(48f, 15f, 48f, 81f, stroke);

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

        fill.Color = Color.Argb(96, 18, 22, 18);
        c.DrawOval(new RectF(16f, 26f, 88f, 88f), fill);

        fill.Color = Color.Rgb(138, 144, 142);
        c.DrawRoundRect(new RectF(20f, 58f, 76f, 84f), 5f, 5f, fill);
        stroke.Color = Color.Rgb(94, 66, 42);
        stroke.StrokeWidth = 3.8f;
        c.DrawLine(26f, 46f, 24f, 80f, stroke);
        c.DrawLine(70f, 46f, 72f, 80f, stroke);
        c.DrawLine(26f, 54f, 70f, 76f, stroke);
        c.DrawLine(70f, 54f, 26f, 76f, stroke);

        fill.Color = Color.Rgb(150, 114, 78);
        c.DrawRoundRect(new RectF(14f, 18f, 82f, 58f), 6f, 6f, fill);
        fill.Color = Color.Rgb(116, 86, 56);
        c.DrawRect(22f, 26f, 74f, 50f, fill);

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

        fill.Color = Color.Rgb(92, 68, 46);
        c.DrawRoundRect(new RectF(4f, 4f, 60f, 60f), 6f, 6f, fill);
        stroke.Color = Color.Rgb(126, 98, 68);
        stroke.StrokeWidth = 2.0f;
        c.DrawRoundRect(new RectF(4f, 4f, 60f, 60f), 6f, 6f, stroke);

        stroke.Color = Color.Rgb(72, 52, 34);
        stroke.StrokeWidth = 3.0f;
        for (float ry = 15f; ry <= 51f; ry += 12f) c.DrawLine(9f, ry, 55f, ry, stroke);

        for (float ry = 15f; ry <= 51f; ry += 12f)
        {
            for (float rx = 14f; rx <= 50f; rx += 9f)
            {
                if (stage == 0)
                {
                    fill.Color = Color.Rgb(166, 140, 94);
                    c.DrawCircle(rx, ry, 1.6f, fill);
                }
                else if (stage == 1)
                {
                    fill.Color = Color.Rgb(108, 156, 78);
                    c.DrawOval(new RectF(rx - 3.2f, ry - 4.2f, rx + 3.2f, ry + 1.8f), fill);
                }
                else if (stage == 2)
                {
                    fill.Color = Color.Rgb(84, 140, 66);
                    c.DrawCircle(rx, ry - 1.5f, 4.4f, fill);
                    fill.Color = Color.Rgb(124, 176, 86);
                    c.DrawCircle(rx - 1.2f, ry - 2.8f, 2.4f, fill);
                }
                else
                {
                    fill.Color = Color.Rgb(186, 148, 56);
                    c.DrawOval(new RectF(rx - 4.2f, ry - 6.2f, rx + 4.2f, ry + 2.4f), fill);
                    fill.Color = Color.Rgb(238, 202, 96);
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

        fill.Color = Color.Argb(92, 20, 28, 18);
        c.DrawOval(new RectF(22f, 54f, 84f, 86f), fill);

        fill.Color = Color.Rgb(102, 70, 44);
        c.DrawRoundRect(new RectF(42f, 54f, 54f, 80f), 3f, 3f, fill);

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

    private static Bitmap BakeTreeStump(bool withSapling)
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        fill.Color = Color.Argb(75, 22, 26, 18);
        c.DrawOval(new RectF(32f, 56f, 66f, 76f), fill);

        // Cut timber stump with growth rings
        fill.Color = Color.Rgb(106, 72, 46);
        c.DrawRoundRect(new RectF(36f, 52f, 60f, 72f), 5f, 5f, fill);
        fill.Color = Color.Rgb(186, 146, 98);
        c.DrawOval(new RectF(37f, 48f, 59f, 60f), fill);
        stroke.Color = Color.Rgb(136, 98, 60);
        stroke.StrokeWidth = 1.4f;
        c.DrawOval(new RectF(42f, 51f, 54f, 57f), stroke);

        if (withSapling)
        {
            // Small regrowing green sprout beside the stump
            stroke.Color = Color.Rgb(86, 128, 66);
            stroke.StrokeWidth = 2.6f;
            c.DrawLine(62f, 66f, 64f, 44f, stroke);
            fill.Color = Color.Rgb(108, 158, 82);
            c.DrawCircle(58f, 45f, 7.5f, fill);
            c.DrawCircle(69f, 42f, 7.0f, fill);
            fill.Color = Color.Rgb(144, 188, 102);
            c.DrawCircle(64f, 37f, 6.0f, fill);
        }

        return bmp;
    }

    private static Bitmap BakeDepletedQuarry()
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);

        // Exhausted finite gravel & chipped rubble pit
        fill.Color = Color.Argb(135, 108, 110, 106);
        c.DrawOval(new RectF(22f, 44f, 76f, 76f), fill);
        fill.Color = Color.Rgb(146, 150, 146);
        c.DrawCircle(36f, 58f, 6.5f, fill);
        c.DrawCircle(54f, 64f, 5.5f, fill);
        c.DrawCircle(62f, 54f, 4.8f, fill);
        fill.Color = Color.Rgb(176, 180, 174);
        c.DrawCircle(44f, 53f, 4.2f, fill);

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

        fill.Color = Color.Argb(85, 22, 26, 22);
        c.DrawOval(new RectF(18f, 48f, 82f, 82f), fill);

        using var rock = new Path();
        if (variant == 0)
        {
            rock.MoveTo(20f, 62f); rock.LineTo(28f, 32f); rock.LineTo(54f, 24f);
            rock.LineTo(76f, 42f); rock.LineTo(74f, 68f); rock.LineTo(42f, 74f); rock.Close();
        }
        else
        {
            rock.MoveTo(22f, 64f); rock.LineTo(34f, 28f); rock.LineTo(64f, 30f);
            rock.LineTo(78f, 54f); rock.LineTo(64f, 74f); rock.LineTo(30f, 72f); rock.Close();
        }

        fill.Color = Color.Rgb(144, 150, 146);
        c.DrawPath(rock, fill);

        using var facet = new Path();
        facet.MoveTo(28f, 34f); facet.LineTo(54f, 25f); facet.LineTo(66f, 42f); facet.LineTo(44f, 48f); facet.Close();
        fill.Color = Color.Rgb(186, 192, 186);
        c.DrawPath(facet, fill);

        stroke.Color = Color.Rgb(92, 98, 96);
        stroke.StrokeWidth = 2.0f;
        c.DrawPath(rock, stroke);

        fill.Color = Color.Rgb(126, 132, 128);
        c.DrawOval(new RectF(58f, 60f, 80f, 76f), fill);
        fill.Color = Color.Rgb(94, 122, 76);
        c.DrawOval(new RectF(26f, 56f, 42f, 66f), fill);

        return bmp;
    }

    private static Bitmap BakeBerryBush(bool hasBerries)
    {
        var bmp = Bitmap.CreateBitmap(StructureSpritePx, StructureSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);

        fill.Color = Color.Argb(80, 18, 26, 18);
        c.DrawOval(new RectF(22f, 52f, 78f, 80f), fill);

        if (hasBerries)
        {
            DrawScallopedCrown(c, fill, 48f, 52f, 24f, Color.Rgb(52, 90, 54));
            DrawScallopedCrown(c, fill, 46f, 46f, 18f, Color.Rgb(76, 118, 68));
            fill.Color = Color.Rgb(196, 56, 72);
            c.DrawCircle(36f, 46f, 3.6f, fill);
            c.DrawCircle(42f, 42f, 3.2f, fill);
            c.DrawCircle(56f, 44f, 3.8f, fill);
            c.DrawCircle(52f, 54f, 3.4f, fill);
            c.DrawCircle(44f, 56f, 3.2f, fill);
            c.DrawCircle(60f, 52f, 3.0f, fill);
        }
        else
        {
            // Clearly sparser, pruned bare-twig silhouette so depleted vs ripe reads unmistakably (incl. colorblind!)
            using var twig = new Paint(PaintFlags.AntiAlias) { StrokeWidth = 2.6f, StrokeCap = Paint.Cap.Round };
            twig.SetStyle(Paint.Style.Stroke);
            twig.Color = Color.Rgb(102, 82, 58);
            c.DrawLine(48f, 64f, 34f, 44f, twig);
            c.DrawLine(48f, 64f, 49f, 40f, twig);
            c.DrawLine(48f, 64f, 64f, 46f, twig);
            c.DrawLine(42f, 54f, 30f, 52f, twig);
            c.DrawLine(54f, 56f, 66f, 56f, twig);
            DrawScallopedCrown(c, fill, 48f, 56f, 12f, Color.Argb(180, 96, 108, 76));
        }

        return bmp;
    }

    private static Bitmap BakeVillagerSprite(int role, bool facingLeft, int frame)
    {
        var bmp = Bitmap.CreateBitmap(VillagerSpritePx, VillagerSpritePx, Bitmap.Config.Argb8888!);
        using var c = new Canvas(bmp);
        using var fill = new Paint(PaintFlags.AntiAlias);
        using var stroke = new Paint(PaintFlags.AntiAlias);
        fill.SetStyle(Paint.Style.Fill);
        stroke.SetStyle(Paint.Style.Stroke);

        fill.Color = Color.Argb(96, 18, 22, 16);
        c.DrawOval(new RectF(18f, 49f, 46f, 58f), fill);

        c.Save();
        if (facingLeft) c.Scale(-1f, 1f, 32f, 32f);

        float bob = frame == 0 ? 0f : -1.8f;
        float leftFootDx = frame == 1 ? -4.5f : (frame == 2 ? 4.0f : -1.5f);
        float rightFootDx = frame == 1 ? 4.5f : (frame == 2 ? -4.0f : 1.5f);
        float armSwing = frame == 1 ? 4.0f : (frame == 2 ? -3.5f : 0f);

        Color tunicColor = role switch
        {
            0 => Color.Rgb(220, 224, 210), // Elena — Healer sage-linen
            1 => Color.Rgb(188, 108, 68),  // Tarek — Cook terracotta
            2 => Color.Rgb(82, 114, 152),  // Bram — Builder dusty indigo
            3 => Color.Rgb(96, 138, 82),   // Nora — Farmer moss green
            4 => Color.Rgb(108, 92, 138),  // Soren — Scout slate-plum
            _ => Color.Rgb(174, 132, 74),  // Mila — Artisan warm ochre
        };
        Color hairColor = role switch
        {
            0 => Color.Rgb(72, 54, 42),
            1 => Color.Rgb(46, 36, 32),
            2 => Color.Rgb(126, 86, 52),
            3 => Color.Rgb(154, 114, 62),
            4 => Color.Rgb(64, 58, 56),
            _ => Color.Rgb(98, 62, 42),
        };

        fill.Color = Color.Rgb(68, 50, 36);
        c.DrawRoundRect(new RectF(24f + leftFootDx, 43f, 31f + leftFootDx, 54f), 3f, 3f, fill);
        c.DrawRoundRect(new RectF(33f + rightFootDx, 43f, 40f + rightFootDx, 54f), 3f, 3f, fill);

        fill.Color = Darken(tunicColor, 0.80f);
        c.DrawRoundRect(new RectF(18f - (armSwing * 0.4f), 28f + bob, 25f - (armSwing * 0.4f), 42f + bob), 3.5f, 3.5f, fill);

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

        // Distinct per-pioneer vestment / apron / satchel detail
        if (role == 1)
        {
            fill.Color = Color.Rgb(238, 232, 214);
            c.DrawRect(27f, 31f + bob, 39f, 44f + bob, fill);
        }
        else if (role == 0)
        {
            fill.Color = Color.Rgb(186, 68, 62);
            c.DrawRect(31f, 31f + bob, 34f, 39f + bob, fill);
            c.DrawRect(29f, 33.5f + bob, 36f, 36.5f + bob, fill);
        }
        else if (role == 2)
        {
            // Carpenter leather apron pocket
            fill.Color = Color.Rgb(126, 86, 52);
            c.DrawRect(25f, 34f + bob, 39f, 44f + bob, fill);
        }
        else if (role == 5)
        {
            // Artisan sash
            stroke.Color = Color.Rgb(230, 198, 128);
            stroke.StrokeWidth = 2.6f;
            c.DrawLine(24f, 28f + bob, 40f, 42f + bob, stroke);
        }

        fill.Color = Color.Rgb(86, 58, 36);
        c.DrawRect(21.5f, 38f + bob, 42.5f, 41.2f + bob, fill);

        fill.Color = tunicColor;
        c.DrawRoundRect(new RectF(36f + (armSwing * 0.5f), 28f + bob, 44f + (armSwing * 0.5f), 41f + bob), 3.5f, 3.5f, fill);
        fill.Color = Color.Rgb(238, 204, 174);
        c.DrawCircle(40f + (armSwing * 0.6f), 41f + bob, 3.2f, fill);

        fill.Color = Color.Rgb(242, 210, 180);
        c.DrawCircle(32.5f, 19.5f + bob, 7.6f, fill);
        stroke.Color = Color.Rgb(76, 56, 44);
        stroke.StrokeWidth = 1.3f;
        c.DrawCircle(32.5f, 19.5f + bob, 7.6f, stroke);

        fill.Color = Color.Rgb(42, 34, 30);
        c.DrawCircle(36.2f, 19.8f + bob, 1.3f, fill);

        if (role == 3)
        {
            // Farmer wide straw sunhat
            fill.Color = Color.Rgb(218, 188, 118);
            c.DrawOval(new RectF(19f, 11f + bob, 46f, 17.5f + bob), fill);
            c.DrawOval(new RectF(25f, 7.5f + bob, 40f, 15f + bob), fill);
            stroke.Color = Color.Rgb(138, 108, 60);
            stroke.StrokeWidth = 1.3f;
            c.DrawOval(new RectF(19f, 11f + bob, 46f, 17.5f + bob), stroke);
        }
        else if (role == 0)
        {
            fill.Color = Color.Rgb(236, 234, 224);
            c.DrawArc(new RectF(24f, 10.5f + bob, 41f, 24f + bob), 185f, 170f, true, fill);
        }
        else if (role == 4)
        {
            fill.Color = Color.Rgb(118, 126, 134);
            c.DrawArc(new RectF(23.5f, 10f + bob, 41.5f, 23f + bob), 185f, 175f, true, fill);
            c.DrawRect(22f, 15.5f + bob, 43f, 17.8f + bob, fill);
        }
        else if (role == 1)
        {
            // Warm cook cloth cap
            fill.Color = Color.Rgb(240, 234, 218);
            c.DrawOval(new RectF(24f, 8.5f + bob, 41f, 16.5f + bob), fill);
        }
        else if (role == 2)
        {
            // Carpenter leather flat cap
            fill.Color = Color.Rgb(118, 80, 48);
            c.DrawArc(new RectF(24f, 10.5f + bob, 42f, 22f + bob), 185f, 175f, true, fill);
        }
        else
        {
            // Artisan hair with crimson headband
            fill.Color = hairColor;
            c.DrawArc(new RectF(24.5f, 11.2f + bob, 40.5f, 25f + bob), 175f, 185f, true, fill);
            fill.Color = Color.Rgb(196, 86, 68);
            c.DrawRect(25f, 14.5f + bob, 40f, 16.8f + bob, fill);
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
        if (facingLeft) c.Scale(-1f, 1f, 32f, 32f);

        float bob = frame == 0 ? 0f : -2.0f;
        float stride = frame == 0 ? 3.5f : -3.5f;

        fill.Color = Color.Rgb(42, 34, 34);
        c.DrawRoundRect(new RectF(24f - stride, 43f, 31f - stride, 54f), 3f, 3f, fill);
        c.DrawRoundRect(new RectF(33f + stride, 43f, 40f + stride, 54f), 3f, 3f, fill);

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

        fill.Color = Color.Rgb(224, 192, 166);
        c.DrawCircle(32.5f, 19.5f + bob, 7.2f, fill);
        fill.Color = Color.Rgb(84, 32, 34);
        c.DrawArc(new RectF(23.5f, 10f + bob, 41.5f, 25f + bob), 170f, 195f, true, fill);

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

    private static void RecycleAndDispose(Bitmap? bmp)
    {
        if (bmp is null) return;
        if (!bmp.IsRecycled) bmp.Recycle();
        bmp.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RecycleAndDispose(_worldMapBitmap);
        _worldMapBitmap = null;
        RecycleAndDispose(StockpileSprite);
        RecycleAndDispose(HearthSprite);
        RecycleAndDispose(CabinSprite);
        RecycleAndDispose(MedicalTentSprite);
        RecycleAndDispose(WatchtowerSprite);
        RecycleAndDispose(PineTreeSprite);
        RecycleAndDispose(OakTreeSprite);
        RecycleAndDispose(TreeStumpSprite);
        RecycleAndDispose(SaplingSprite);
        RecycleAndDispose(BoulderSpriteA);
        RecycleAndDispose(BoulderSpriteB);
        RecycleAndDispose(DepletedQuarrySprite);
        RecycleAndDispose(BerryBushSprite);
        RecycleAndDispose(PickedBerryBushSprite);
        for (int i = 0; i < BlueprintStages.Length; i++) RecycleAndDispose(BlueprintStages[i]);
        for (int i = 0; i < CropStages.Length; i++) RecycleAndDispose(CropStages[i]);
        for (int r = 0; r < 6; r++)
            for (int f = 0; f < 2; f++)
                for (int k = 0; k < 3; k++)
                    RecycleAndDispose(_villagers[r, f, k]);
        for (int f = 0; f < 2; f++)
            for (int k = 0; k < 2; k++)
                RecycleAndDispose(_raiders[f, k]);
    }
}
