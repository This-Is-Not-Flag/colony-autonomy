using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Views;
using ColonyAutonomy.Simulation2D;

namespace ColonyAutonomy.AndroidDemo;

/// <summary>
/// Lightweight hardware-accelerated 2D Canvas settlement renderer with pre-allocated Paint/RectF/Path
/// instances (zero per-frame Paint/Rect allocations in OnDraw), pinch-to-zoom, drag pan, and tap hit-testing.
/// </summary>
public sealed class ColonyCanvasView : View, ScaleGestureDetector.IOnScaleGestureListener
{
    private const float BaseTileSizePx = 56.0f;
    private const float MinZoom = 0.52f;
    private const float MaxZoom = 2.60f;

    private static readonly Color[] RoleTunicColors =
    [
        Color.Rgb(46, 178, 165),   // Medic teal
        Color.Rgb(235, 164, 52),   // Cook amber
        Color.Rgb(68, 146, 232),   // Builder cobalt
        Color.Rgb(84, 189, 98),    // Grower emerald
        Color.Rgb(166, 118, 224),  // Defender violet
        Color.Rgb(218, 128, 86),   // Gatherer ochre
    ];

    private readonly StandaloneColonySession _session;
    private readonly ScaleGestureDetector _scaleDetector;

    // Camera transform in tile coordinates
    private float _cameraCenterTileX = 15.0f;
    private float _cameraCenterTileY = 11.5f;
    private float _zoom = 1.05f;
    private bool _cameraInitialized;

    // Touch gesture tracking
    private float _touchDownX;
    private float _touchDownY;
    private float _lastTouchX;
    private float _lastTouchY;
    private bool _isDragging;
    private bool _wasScaling;

    // Pre-allocated Paint / RectF / Path objects and cached static terrain bitmap to avoid OnDraw JNI/heap churn
    private const int CachedTilePx = 32;
    private Bitmap? _terrainCacheBitmap;
    private int _terrainCacheSeed = int.MinValue;
    private int _terrainCacheW;
    private int _terrainCacheH;
    private readonly Rect _terrainSrcRect = new();
    private readonly RectF _terrainDstRect = new();
    private readonly Paint _bitmapPaint = new(PaintFlags.FilterBitmap);
    private readonly Paint _fillPaint = new(PaintFlags.AntiAlias) { Color = Color.White };
    private readonly Paint _strokePaint = new(PaintFlags.AntiAlias);
    private readonly Paint _blueprintPaint = new(PaintFlags.AntiAlias);
    private readonly Paint _pathLinePaint = new(PaintFlags.AntiAlias);
    private readonly Paint _textPaint = new(PaintFlags.AntiAlias) { TextAlign = Paint.Align.Center };
    private readonly Paint _cuePaint = new(PaintFlags.AntiAlias) { TextAlign = Paint.Align.Center };
    private readonly RectF _rect = new();
    private readonly Path _trianglePath = new();

    private readonly Color _bgDeep = Color.Rgb(17, 26, 22);
    private readonly Color _meadowA = Color.Rgb(47, 79, 55);
    private readonly Color _meadowB = Color.Rgb(43, 73, 51);
    private readonly Color _fertileA = Color.Rgb(76, 61, 44);
    private readonly Color _fertileB = Color.Rgb(70, 56, 40);
    private readonly Color _creekA = Color.Rgb(34, 96, 134);
    private readonly Color _creekB = Color.Rgb(41, 112, 152);
    private readonly Color _stoneRidge = Color.Rgb(68, 74, 78);
    private readonly Color _timberGlade = Color.Rgb(36, 63, 45);
    private readonly Color _gridLine = Color.Argb(28, 255, 255, 255);
    private readonly Color _shadowColor = Color.Argb(95, 0, 0, 0);
    private readonly Color _blueprintCyan = Color.Rgb(79, 212, 245);

    public event Action<float, float>? WorldTileTapped;

    public ColonyCanvasView(Context context, StandaloneColonySession session) : base(context)
    {
        _session = session;
        _scaleDetector = new ScaleGestureDetector(context, this);

        _fillPaint.SetStyle(Paint.Style.Fill);
        _strokePaint.SetStyle(Paint.Style.Stroke);
        _strokePaint.StrokeWidth = 2.0f;

        _blueprintPaint.SetStyle(Paint.Style.Stroke);
        _blueprintPaint.StrokeWidth = 3.0f;
        _blueprintPaint.Color = _blueprintCyan;
        _blueprintPaint.SetPathEffect(new DashPathEffect([10f, 6f], 0f));

        _pathLinePaint.SetStyle(Paint.Style.Stroke);
        _pathLinePaint.StrokeWidth = 2.5f;
        _pathLinePaint.Color = Color.Argb(180, 79, 212, 245);
        _pathLinePaint.SetPathEffect(new DashPathEffect([8f, 6f], 0f));

        _textPaint.Color = Color.Rgb(242, 246, 240);
        _textPaint.FakeBoldText = true;
        _cuePaint.FakeBoldText = true;
    }

    public void CenterOnSettlement()
    {
        _cameraCenterTileX = 14.8f;
        _cameraCenterTileY = 11.4f;
        if (Width > 0 && Height > 0)
        {
            float fitZoomX = Width / (16.5f * BaseTileSizePx);
            float fitZoomY = Height / (18.5f * BaseTileSizePx);
            _zoom = Math.Clamp(Math.Min(fitZoomX, fitZoomY), 0.85f, 1.55f);
        }
        else
        {
            _zoom = 1.18f;
        }

        Invalidate();
    }

    public bool OnScale(ScaleGestureDetector? detector)
    {
        if (detector is null)
        {
            return false;
        }

        _wasScaling = true;
        _zoom = Math.Clamp(_zoom * detector.ScaleFactor, MinZoom, MaxZoom);
        Invalidate();
        return true;
    }

    public bool OnScaleBegin(ScaleGestureDetector? detector)
    {
        _wasScaling = true;
        return true;
    }

    public void OnScaleEnd(ScaleGestureDetector? detector)
    {
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null)
        {
            return false;
        }

        _scaleDetector.OnTouchEvent(e);

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _touchDownX = e.GetX();
                _touchDownY = e.GetY();
                _lastTouchX = _touchDownX;
                _lastTouchY = _touchDownY;
                _isDragging = false;
                _wasScaling = false;
                return true;

            case MotionEventActions.Move:
                if (e.PointerCount == 1 && !_scaleDetector.IsInProgress && !_wasScaling)
                {
                    float dx = e.GetX() - _lastTouchX;
                    float dy = e.GetY() - _lastTouchY;
                    float totalDx = e.GetX() - _touchDownX;
                    float totalDy = e.GetY() - _touchDownY;
                    if ((totalDx * totalDx) + (totalDy * totalDy) > 256.0f)
                    {
                        _isDragging = true;
                    }

                    if (_isDragging)
                    {
                        float tilePx = BaseTileSizePx * _zoom;
                        _cameraCenterTileX = Math.Clamp(_cameraCenterTileX - (dx / tilePx), 2.0f, _session.World.MapWidth - 2.0f);
                        _cameraCenterTileY = Math.Clamp(_cameraCenterTileY - (dy / tilePx), 2.0f, _session.World.MapHeight - 2.0f);
                        Invalidate();
                    }

                    _lastTouchX = e.GetX();
                    _lastTouchY = e.GetY();
                }

                return true;

            case MotionEventActions.Up:
                if (!_isDragging && !_wasScaling)
                {
                    ScreenToWorldTile(e.GetX(), e.GetY(), out float wx, out float wy);
                    WorldTileTapped?.Invoke(wx, wy);
                    Invalidate();
                }

                return true;
        }

        return base.OnTouchEvent(e);
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        if (!_cameraInitialized && w > 0 && h > 0)
        {
            _cameraInitialized = true;
            CenterOnSettlement();
        }
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        canvas.DrawColor(_bgDeep);

        int viewW = Width;
        int viewH = Height;
        if (viewW <= 0 || viewH <= 0)
        {
            return;
        }

        ColonySettlement2D world = _session.World;
        float tilePx = BaseTileSizePx * _zoom;
        float originX = (viewW * 0.5f) - (_cameraCenterTileX * tilePx);
        float originY = (viewH * 0.5f) - (_cameraCenterTileY * tilePx);

        long tick = world.GameTick;
        float pulse = 0.5f + (0.5f * MathF.Sin(tick * 0.18f));

        // 1. Pre-cached static terrain + subtle grid drawn in ONE JNI DrawBitmap call (eliminates ~825 JNI calls/frame)
        DrawCachedTerrain(canvas, world, originX, originY, tilePx, tick);

        // 2. Resource nodes (timber trees, boulders, wild berry bushes)
        DrawResourceNodes(canvas, world, originX, originY, tilePx, viewW, viewH);

        // 3. Settlement structures & cyan blueprints
        DrawStructures(canvas, world, originX, originY, tilePx, viewW, viewH, pulse);

        // 4. Active fires
        DrawFires(canvas, world, originX, originY, tilePx, pulse);

        // 5. Perimeter raiders
        DrawRaiders(canvas, world, originX, originY, tilePx, pulse);

        // 6. Living moving inhabitants
        DrawInhabitants(canvas, world, originX, originY, tilePx, viewW, viewH, tick, pulse);

        // 7. Selection highlight overlay
        DrawInspectionOverlay(canvas, world, originX, originY, tilePx, pulse);

        // 8. Floating harvest / construction / crisis cues
        DrawFloatingCues(canvas, world, originX, originY, tilePx);
    }

    private void EnsureTerrainCache(ColonySettlement2D world)
    {
        if (_terrainCacheBitmap is not null &&
            !_terrainCacheBitmap.IsRecycled &&
            _terrainCacheSeed == world.Seed &&
            _terrainCacheW == world.MapWidth &&
            _terrainCacheH == world.MapHeight)
        {
            return;
        }

        _terrainCacheBitmap?.Recycle();
        _terrainCacheBitmap?.Dispose();

        int bmpW = world.MapWidth * CachedTilePx;
        int bmpH = world.MapHeight * CachedTilePx;
        _terrainCacheBitmap = Bitmap.CreateBitmap(bmpW, bmpH, Bitmap.Config.Rgb565!);
        _terrainCacheSeed = world.Seed;
        _terrainCacheW = world.MapWidth;
        _terrainCacheH = world.MapHeight;
        _terrainSrcRect.Set(0, 0, bmpW, bmpH);

        using var c = new Canvas(_terrainCacheBitmap);
        for (int ty = 0; ty < world.MapHeight; ty++)
        {
            float py = ty * CachedTilePx;
            for (int tx = 0; tx < world.MapWidth; tx++)
            {
                float px = tx * CachedTilePx;
                TerrainKind terrain = world.GetTerrain(tx, ty);
                bool alt = ((tx + ty) & 1) == 0;
                _fillPaint.Color = terrain switch
                {
                    TerrainKind.FertileSoil => alt ? _fertileA : _fertileB,
                    TerrainKind.WaterCreek => alt ? _creekA : _creekB,
                    TerrainKind.StoneRidge => _stoneRidge,
                    TerrainKind.TimberGlade => _timberGlade,
                    _ => alt ? _meadowA : _meadowB,
                };
                c.DrawRect(px, py, px + CachedTilePx + 0.5f, py + CachedTilePx + 0.5f, _fillPaint);
            }
        }

        _strokePaint.Color = _gridLine;
        _strokePaint.StrokeWidth = 1.0f;
        for (int tx = 0; tx <= world.MapWidth; tx++)
        {
            float x = tx * CachedTilePx;
            c.DrawLine(x, 0f, x, bmpH, _strokePaint);
        }

        for (int ty = 0; ty <= world.MapHeight; ty++)
        {
            float y = ty * CachedTilePx;
            c.DrawLine(0f, y, bmpW, y, _strokePaint);
        }
    }

    private void DrawCachedTerrain(
        Canvas canvas,
        ColonySettlement2D world,
        float originX,
        float originY,
        float tilePx,
        long tick)
    {
        EnsureTerrainCache(world);
        if (_terrainCacheBitmap is null)
        {
            return;
        }

        _terrainDstRect.Set(
            originX,
            originY,
            originX + (world.MapWidth * tilePx),
            originY + (world.MapHeight * tilePx));
        canvas.DrawBitmap(_terrainCacheBitmap, _terrainSrcRect, _terrainDstRect, _bitmapPaint);

        // Lightweight animated water shimmer (only 8 dashes total)
        _fillPaint.Color = Color.Argb(60, 185, 236, 255);
        int phase = (int)((tick / 12L) % 3L);
        for (int ty = phase; ty < world.MapHeight; ty += 3)
        {
            int creekX = 27 + (int)MathF.Round(MathF.Sin(ty * 0.35f) * 1.4f);
            float px = originX + (creekX * tilePx);
            float py = originY + (ty * tilePx);
            canvas.DrawRect(px + (tilePx * 0.15f), py + (tilePx * 0.44f), px + (tilePx * 0.85f), py + (tilePx * 0.56f), _fillPaint);
        }
    }

    private void DrawResourceNodes(
        Canvas canvas,
        ColonySettlement2D world,
        float originX,
        float originY,
        float tilePx,
        int viewW,
        int viewH)
    {
        IReadOnlyList<ResourceNode2D> nodes = world.ResourceNodes;
        for (int i = 0; i < nodes.Count; i++)
        {
            ResourceNode2D n = nodes[i];
            if (n.RemainingYield <= 0)
            {
                continue;
            }

            float cx = originX + ((n.TileX + 0.5f) * tilePx);
            float cy = originY + ((n.TileY + 0.5f) * tilePx);
            if (cx < -tilePx || cx > viewW + tilePx || cy < -tilePx || cy > viewH + tilePx)
            {
                continue;
            }

            float r = tilePx * 0.36f;
            if (n.Kind == ResourceNodeKind.TimberTree)
            {
                // Ground shadow
                _fillPaint.Color = _shadowColor;
                canvas.DrawCircle(cx + (r * 0.18f), cy + (r * 0.25f), r * 0.95f, _fillPaint);
                // Trunk
                _fillPaint.Color = Color.Rgb(108, 72, 44);
                canvas.DrawRect(cx - (r * 0.22f), cy + (r * 0.1f), cx + (r * 0.22f), cy + (r * 0.85f), _fillPaint);
                // Layered pine canopy
                _fillPaint.Color = Color.Rgb(28, 96, 56);
                canvas.DrawCircle(cx, cy - (r * 0.05f), r * 0.95f, _fillPaint);
                _fillPaint.Color = Color.Rgb(46, 134, 74);
                canvas.DrawCircle(cx - (r * 0.12f), cy - (r * 0.22f), r * 0.65f, _fillPaint);
            }
            else if (n.Kind == ResourceNodeKind.StoneBoulder)
            {
                _fillPaint.Color = _shadowColor;
                canvas.DrawCircle(cx + (r * 0.15f), cy + (r * 0.22f), r * 0.85f, _fillPaint);
                _fillPaint.Color = Color.Rgb(118, 126, 134);
                _rect.Set(cx - (r * 0.9f), cy - (r * 0.65f), cx + (r * 0.85f), cy + (r * 0.7f));
                canvas.DrawRoundRect(_rect, r * 0.35f, r * 0.35f, _fillPaint);
                _fillPaint.Color = Color.Rgb(156, 165, 173);
                _rect.Set(cx - (r * 0.65f), cy - (r * 0.50f), cx + (r * 0.30f), cy + (r * 0.10f));
                canvas.DrawRoundRect(_rect, r * 0.25f, r * 0.25f, _fillPaint);
            }
            else
            {
                // Wild berry bush
                _fillPaint.Color = Color.Rgb(42, 118, 62);
                canvas.DrawCircle(cx, cy, r * 0.78f, _fillPaint);
                _fillPaint.Color = Color.Rgb(220, 66, 94);
                canvas.DrawCircle(cx - (r * 0.32f), cy - (r * 0.18f), r * 0.20f, _fillPaint);
                canvas.DrawCircle(cx + (r * 0.28f), cy - (r * 0.10f), r * 0.20f, _fillPaint);
                canvas.DrawCircle(cx, cy + (r * 0.28f), r * 0.20f, _fillPaint);
            }
        }
    }

    private void DrawStructures(
        Canvas canvas,
        ColonySettlement2D world,
        float originX,
        float originY,
        float tilePx,
        int viewW,
        int viewH,
        float pulse)
    {
        IReadOnlyList<Structure2D> list = world.Structures;
        for (int i = 0; i < list.Count; i++)
        {
            Structure2D s = list[i];
            float px = originX + (s.TileX * tilePx);
            float py = originY + (s.TileY * tilePx);
            if (px < -tilePx || px > viewW + tilePx || py < -tilePx || py > viewH + tilePx)
            {
                continue;
            }

            float pad = tilePx * 0.08f;
            float cx = px + (tilePx * 0.5f);
            float cy = py + (tilePx * 0.5f);

            if (s.IsBlueprint)
            {
                _fillPaint.Color = Color.Argb(48, 79, 212, 245);
                _rect.Set(px + pad, py + pad, px + tilePx - pad, py + tilePx - pad);
                canvas.DrawRoundRect(_rect, 6f, 6f, _fillPaint);
                canvas.DrawRoundRect(_rect, 6f, 6f, _blueprintPaint);

                // Construction progress bar
                float barW = tilePx - (pad * 3.0f);
                float barY = py + tilePx - (pad * 2.4f);
                _fillPaint.Color = Color.Argb(180, 14, 24, 28);
                canvas.DrawRect(px + (pad * 1.5f), barY, px + (pad * 1.5f) + barW, barY + Math.Max(4f, tilePx * 0.12f), _fillPaint);
                _fillPaint.Color = Color.Rgb(79, 212, 245);
                canvas.DrawRect(px + (pad * 1.5f), barY, px + (pad * 1.5f) + (barW * Math.Clamp(s.BuildProgress, 0f, 1f)), barY + Math.Max(4f, tilePx * 0.12f), _fillPaint);
                continue;
            }

            switch (s.Kind)
            {
                case StructureKind.StockpileDepot:
                    _fillPaint.Color = Color.Rgb(118, 92, 64);
                    _rect.Set(px + pad, py + pad, px + tilePx - pad, py + tilePx - pad);
                    canvas.DrawRoundRect(_rect, 6f, 6f, _fillPaint);
                    _strokePaint.Color = Color.Rgb(196, 162, 118);
                    _strokePaint.StrokeWidth = 2.0f;
                    canvas.DrawRoundRect(_rect, 6f, 6f, _strokePaint);
                    // Mini crates & stacked logs
                    _fillPaint.Color = Color.Rgb(166, 116, 68);
                    canvas.DrawRect(px + (tilePx * 0.18f), py + (tilePx * 0.22f), px + (tilePx * 0.48f), py + (tilePx * 0.48f), _fillPaint);
                    _fillPaint.Color = Color.Rgb(148, 160, 170);
                    canvas.DrawRect(px + (tilePx * 0.54f), py + (tilePx * 0.22f), px + (tilePx * 0.82f), py + (tilePx * 0.48f), _fillPaint);
                    _fillPaint.Color = Color.Rgb(236, 184, 72);
                    canvas.DrawRect(px + (tilePx * 0.26f), py + (tilePx * 0.56f), px + (tilePx * 0.74f), py + (tilePx * 0.80f), _fillPaint);
                    break;

                case StructureKind.HearthKitchen:
                    // Warm radial glow
                    _fillPaint.Color = Color.Argb((int)(45 + (35 * pulse)), 255, 152, 48);
                    canvas.DrawCircle(cx, cy, tilePx * (0.55f + (0.08f * pulse)), _fillPaint);
                    // Stone ring
                    _fillPaint.Color = Color.Rgb(108, 112, 116);
                    canvas.DrawCircle(cx, cy, tilePx * 0.36f, _fillPaint);
                    // Animated flame core
                    _fillPaint.Color = Color.Rgb(245, 118, 32);
                    canvas.DrawCircle(cx, cy, tilePx * (0.22f + (0.04f * pulse)), _fillPaint);
                    _fillPaint.Color = Color.Rgb(255, 224, 102);
                    canvas.DrawCircle(cx, cy - (tilePx * 0.03f), tilePx * (0.12f + (0.03f * pulse)), _fillPaint);
                    break;

                case StructureKind.CropPlot:
                    _fillPaint.Color = Color.Rgb(84, 62, 42);
                    _rect.Set(px + (pad * 0.6f), py + (pad * 0.6f), px + tilePx - (pad * 0.6f), py + tilePx - (pad * 0.6f));
                    canvas.DrawRoundRect(_rect, 4f, 4f, _fillPaint);
                    // Crop rows growing from seedlings to golden-green harvestable stalks
                    int gR = (int)(74 + (148 * s.GrowthProgress));
                    int gG = (int)(142 + (68 * s.GrowthProgress));
                    int gB = (int)(54 + (12 * (1f - s.GrowthProgress)));
                    _fillPaint.Color = Color.Rgb(Math.Clamp(gR, 0, 255), Math.Clamp(gG, 0, 255), Math.Clamp(gB, 0, 255));
                    float stalkH = tilePx * (0.14f + (0.18f * s.GrowthProgress));
                    for (int row = 0; row < 3; row++)
                    {
                        float ry = py + (tilePx * (0.24f + (row * 0.25f)));
                        canvas.DrawRect(px + (tilePx * 0.16f), ry - (stalkH * 0.35f), px + (tilePx * 0.84f), ry + (stalkH * 0.35f), _fillPaint);
                    }
                    break;

                case StructureKind.ShelterCabin:
                    // Shadow
                    _fillPaint.Color = _shadowColor;
                    _rect.Set(px + pad + 3f, py + pad + 4f, px + tilePx - pad + 3f, py + tilePx - pad + 4f);
                    canvas.DrawRoundRect(_rect, 6f, 6f, _fillPaint);
                    // Timber body
                    _fillPaint.Color = Color.Rgb(138, 92, 58);
                    _rect.Set(px + pad, py + (tilePx * 0.32f), px + tilePx - pad, py + tilePx - pad);
                    canvas.DrawRoundRect(_rect, 4f, 4f, _fillPaint);
                    // Pitched terracotta roof
                    _trianglePath.Reset();
                    _trianglePath.MoveTo(cx, py + (tilePx * 0.06f));
                    _trianglePath.LineTo(px + tilePx - (pad * 0.5f), py + (tilePx * 0.44f));
                    _trianglePath.LineTo(px + (pad * 0.5f), py + (tilePx * 0.44f));
                    _trianglePath.Close();
                    _fillPaint.Color = Color.Rgb(186, 86, 56);
                    canvas.DrawPath(_trianglePath, _fillPaint);
                    // Warm lit window + door
                    _fillPaint.Color = Color.Rgb(255, 214, 112);
                    canvas.DrawRect(px + (tilePx * 0.22f), py + (tilePx * 0.52f), px + (tilePx * 0.42f), py + (tilePx * 0.72f), _fillPaint);
                    _fillPaint.Color = Color.Rgb(82, 52, 32);
                    canvas.DrawRect(px + (tilePx * 0.54f), py + (tilePx * 0.54f), px + (tilePx * 0.76f), py + tilePx - pad, _fillPaint);
                    break;

                case StructureKind.MedicalTent:
                    _fillPaint.Color = Color.Rgb(226, 232, 228);
                    _rect.Set(px + pad, py + pad, px + tilePx - pad, py + tilePx - pad);
                    canvas.DrawRoundRect(_rect, 8f, 8f, _fillPaint);
                    _fillPaint.Color = Color.Rgb(218, 56, 68);
                    canvas.DrawRect(cx - (tilePx * 0.08f), cy - (tilePx * 0.26f), cx + (tilePx * 0.08f), cy + (tilePx * 0.26f), _fillPaint);
                    canvas.DrawRect(cx - (tilePx * 0.26f), cy - (tilePx * 0.08f), cx + (tilePx * 0.26f), cy + (tilePx * 0.08f), _fillPaint);
                    break;

                case StructureKind.Watchtower:
                    // Fortified stone square with corner merlons
                    _fillPaint.Color = Color.Rgb(114, 124, 138);
                    _rect.Set(px + pad, py + pad, px + tilePx - pad, py + tilePx - pad);
                    canvas.DrawRoundRect(_rect, 4f, 4f, _fillPaint);
                    _strokePaint.Color = Color.Rgb(198, 210, 224);
                    _strokePaint.StrokeWidth = 2.5f;
                    canvas.DrawRoundRect(_rect, 4f, 4f, _strokePaint);
                    _fillPaint.Color = Color.Rgb(72, 82, 96);
                    canvas.DrawCircle(cx, cy, tilePx * 0.20f, _fillPaint);
                    _fillPaint.Color = Color.Rgb(255, 202, 74);
                    canvas.DrawCircle(cx, cy, tilePx * 0.08f, _fillPaint);
                    break;
            }
        }
    }

    private void DrawFires(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx, float pulse)
    {
        IReadOnlyList<FireHazard2D> fires = world.Fires;
        for (int i = 0; i < fires.Count; i++)
        {
            FireHazard2D f = fires[i];
            float cx = originX + ((f.TileX + 0.5f) * tilePx);
            float cy = originY + ((f.TileY + 0.5f) * tilePx);
            float r = tilePx * (0.34f + (0.10f * pulse)) * Math.Clamp(f.Intensity, 0.5f, 1.3f);

            _fillPaint.Color = Color.Argb(95, 255, 87, 34);
            canvas.DrawCircle(cx, cy, r * 1.45f, _fillPaint);
            _fillPaint.Color = Color.Rgb(255, 112, 32);
            canvas.DrawCircle(cx, cy, r, _fillPaint);
            _fillPaint.Color = Color.Rgb(255, 238, 88);
            canvas.DrawCircle(cx, cy - (r * 0.12f), r * 0.52f, _fillPaint);
        }
    }

    private void DrawRaiders(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx, float pulse)
    {
        IReadOnlyList<Raider2D> raiders = world.Raiders;
        for (int i = 0; i < raiders.Count; i++)
        {
            Raider2D r = raiders[i];
            float cx = originX + (r.X * tilePx);
            float cy = originY + (r.Y * tilePx);
            float rad = tilePx * 0.30f;

            // Danger pulse aura
            _fillPaint.Color = Color.Argb((int)(65 + (55 * pulse)), 239, 68, 68);
            canvas.DrawCircle(cx, cy, rad * 1.65f, _fillPaint);

            // Diamond hostile icon
            _trianglePath.Reset();
            _trianglePath.MoveTo(cx, cy - rad);
            _trianglePath.LineTo(cx + rad, cy);
            _trianglePath.LineTo(cx, cy + rad);
            _trianglePath.LineTo(cx - rad, cy);
            _trianglePath.Close();
            _fillPaint.Color = Color.Rgb(220, 38, 38);
            canvas.DrawPath(_trianglePath, _fillPaint);

            _strokePaint.Color = Color.Rgb(255, 200, 200);
            _strokePaint.StrokeWidth = 2.0f;
            canvas.DrawPath(_trianglePath, _strokePaint);

            // Health bar
            float barW = tilePx * 0.6f;
            _fillPaint.Color = Color.Argb(200, 20, 20, 20);
            canvas.DrawRect(cx - (barW * 0.5f), cy - rad - 8f, cx + (barW * 0.5f), cy - rad - 3f, _fillPaint);
            _fillPaint.Color = Color.Rgb(239, 68, 68);
            canvas.DrawRect(cx - (barW * 0.5f), cy - rad - 8f, cx - (barW * 0.5f) + (barW * Math.Clamp(r.Health, 0f, 1f)), cy - rad - 3f, _fillPaint);
        }
    }

    private void DrawInhabitants(
        Canvas canvas,
        ColonySettlement2D world,
        float originX,
        float originY,
        float tilePx,
        int viewW,
        int viewH,
        long tick,
        float pulse)
    {
        IReadOnlyList<Inhabitant2D> pawns = world.Inhabitants;
        bool showNames = _zoom >= 0.90f && pawns.Count <= 20;
        string lang = _session.Localization.CurrentLanguageCode;
        _textPaint.TextSize = Math.Clamp(tilePx * 0.24f, 11f, 18f);

        for (int i = 0; i < pawns.Count; i++)
        {
            Inhabitant2D p = pawns[i];
            if (!p.IsLiving)
            {
                continue;
            }

            float cx = originX + (p.X * tilePx);
            float cy = originY + (p.Y * tilePx);
            if (cx < -tilePx || cx > viewW + tilePx || cy < -tilePx || cy > viewH + tilePx)
            {
                continue;
            }

            float bob = (p.Activity != InhabitantActivity.Idle && p.Activity != InhabitantActivity.Resting)
                ? MathF.Sin((tick * 0.35f) + p.PawnId) * (tilePx * 0.05f)
                : 0.0f;
            float r = tilePx * 0.26f;

            // Shadow
            _fillPaint.Color = _shadowColor;
            _rect.Set(cx - r, cy + (r * 0.45f), cx + r, cy + (r * 1.15f));
            canvas.DrawOval(_rect, _fillPaint);

            // Bleeding danger pulse
            if (p.IsBleedingCritically)
            {
                _strokePaint.Color = Color.Argb((int)(140 + (115 * pulse)), 255, 56, 56);
                _strokePaint.StrokeWidth = 3.5f;
                canvas.DrawCircle(cx, cy + bob, r * 1.55f, _strokePaint);
            }

            // Body tunic
            _fillPaint.Color = RoleTunicColors[p.RoleColorIndex % RoleTunicColors.Length];
            canvas.DrawCircle(cx, cy + (r * 0.20f) + bob, r * 0.92f, _fillPaint);
            _strokePaint.Color = Color.Rgb(20, 28, 24);
            _strokePaint.StrokeWidth = 1.8f;
            canvas.DrawCircle(cx, cy + (r * 0.20f) + bob, r * 0.92f, _strokePaint);

            // Head
            _fillPaint.Color = Color.Rgb(246, 218, 188);
            canvas.DrawCircle(cx, cy - (r * 0.42f) + bob, r * 0.58f, _fillPaint);

            // Visible carried cargo dot on shoulder
            if (p.CarriedCargo != CargoKind.None && p.CarriedAmount > 0)
            {
                _fillPaint.Color = p.CarriedCargo switch
                {
                    CargoKind.Wood => Color.Rgb(166, 114, 62),
                    CargoKind.Stone => Color.Rgb(176, 190, 197),
                    CargoKind.RawFood => Color.Rgb(129, 212, 116),
                    _ => Color.Rgb(255, 202, 40),
                };
                canvas.DrawCircle(cx + (r * 0.88f), cy + bob, r * 0.42f, _fillPaint);
            }

            // Miniature task progress bar while working
            if (p.TaskProgress > 0.02f && p.TaskProgress < 0.99f)
            {
                float barW = tilePx * 0.56f;
                float barY = cy - (r * 1.55f);
                _fillPaint.Color = Color.Argb(190, 15, 20, 22);
                canvas.DrawRect(cx - (barW * 0.5f), barY, cx + (barW * 0.5f), barY + 4.5f, _fillPaint);
                _fillPaint.Color = Color.Rgb(126, 232, 168);
                canvas.DrawRect(cx - (barW * 0.5f), barY, cx - (barW * 0.5f) + (barW * p.TaskProgress), barY + 4.5f, _fillPaint);
            }

            // Crisp name tag when zoomed in or selected
            bool isSelected = _session.ActiveInspection.Kind == InspectionTargetKind.Inhabitant &&
                              _session.ActiveInspection.EntityId == p.PawnId;
            if (showNames || isSelected)
            {
                _textPaint.Color = isSelected ? Color.Rgb(130, 238, 255) : Color.Rgb(236, 244, 238);
                canvas.DrawText(p.GetLocalizedName(lang), cx, cy + (r * 2.15f), _textPaint);
            }
        }
    }

    private void DrawInspectionOverlay(
        Canvas canvas,
        ColonySettlement2D world,
        float originX,
        float originY,
        float tilePx,
        float pulse)
    {
        SettlementInspectionTarget target = _session.ActiveInspection;
        if (target.Kind == InspectionTargetKind.None)
        {
            return;
        }

        float cx = target.WorldX;
        float cy = target.WorldY;
        float? targetLineX = null;
        float? targetLineY = null;

        if (target.Kind == InspectionTargetKind.Inhabitant)
        {
            Inhabitant2D? pawn = world.FindInhabitantById(target.EntityId);
            if (pawn is null)
            {
                return;
            }

            cx = pawn.X;
            cy = pawn.Y;
            targetLineX = pawn.TargetX;
            targetLineY = pawn.TargetY;
        }
        else if (target.Kind == InspectionTargetKind.Raider)
        {
            Raider2D? raider = world.FindRaiderById(target.EntityId);
            if (raider is null)
            {
                return;
            }

            cx = raider.X;
            cy = raider.Y;
        }

        float sx = originX + (cx * tilePx);
        float sy = originY + (cy * tilePx);

        if (targetLineX.HasValue && targetLineY.HasValue)
        {
            float tx = originX + (targetLineX.Value * tilePx);
            float ty = originY + (targetLineY.Value * tilePx);
            canvas.DrawLine(sx, sy, tx, ty, _pathLinePaint);
            _fillPaint.Color = Color.Argb(180, 79, 212, 245);
            canvas.DrawCircle(tx, ty, 5.0f, _fillPaint);
        }

        _strokePaint.Color = Color.Rgb(79, 224, 255);
        _strokePaint.StrokeWidth = 3.5f;
        canvas.DrawCircle(sx, sy, tilePx * (0.48f + (0.06f * pulse)), _strokePaint);
    }

    private void DrawFloatingCues(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx)
    {
        ReadOnlySpan<FloatingCue2D> cues = world.FloatingCues;
        _cuePaint.TextSize = Math.Clamp(tilePx * 0.28f, 13f, 20f);
        for (int i = 0; i < cues.Length; i++)
        {
            ref readonly FloatingCue2D cue = ref cues[i];
            if (!cue.Active || string.IsNullOrEmpty(cue.LabelKey))
            {
                continue;
            }

            float sx = originX + (cue.WorldX * tilePx);
            float sy = originY + (cue.WorldY * tilePx);
            int alpha = Math.Clamp(cue.RemainingTicks * 7, 0, 255);
            int rgb = unchecked((int)(cue.ColorArgb & 0x00FFFFFFU));
            _cuePaint.Color = Color.Argb(alpha, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
            string text = cue.NumericAmount > 1
                ? $"{_session.Localization.T(cue.LabelKey)} ({cue.NumericAmount})"
                : _session.Localization.T(cue.LabelKey);
            canvas.DrawText(text, sx, sy, _cuePaint);
        }
    }

    private void ScreenToWorldTile(float screenX, float screenY, out float tileX, out float tileY)
    {
        float tilePx = BaseTileSizePx * _zoom;
        float originX = (Width * 0.5f) - (_cameraCenterTileX * tilePx);
        float originY = (Height * 0.5f) - (_cameraCenterTileY * tilePx);
        tileX = (screenX - originX) / tilePx;
        tileY = (screenY - originY) / tilePx;
    }
}
