using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Views;
using ColonyAutonomy.Simulation2D;

namespace ColonyAutonomy.AndroidDemo;

/// <summary>
/// Redesigned illustrated top-down miniature settlement renderer backed by <see cref="SettlementArtAtlas"/>:
/// draws the pre-baked organic world map (terrain, riverbanks, worn footpaths, wildflower details) in ONE
/// DrawBitmap call, renders differentiated architecture and directional human sprites with tool/carry
/// animations, subtle day/dusk lantern glow, optional dev-only grid overlay, smooth camera focus animation,
/// and contextual selection halo/path preview.
/// </summary>
public sealed class ColonyCanvasView : View, ScaleGestureDetector.IOnScaleGestureListener
{
    private const float BaseTileSizePx = 64.0f;
    private const float MinZoom = 0.52f;
    private const float MaxZoom = 2.65f;

    private readonly StandaloneColonySession _session;
    private readonly SettlementArtAtlas _atlas;
    private readonly ScaleGestureDetector _scaleDetector;

    // Camera state (supports smooth pan-to-focus when tapping Chronicle items!)
    private float _cameraCenterTileX = 14.8f;
    private float _cameraCenterTileY = 11.4f;
    private float _cameraTargetTileX = 14.8f;
    private float _cameraTargetTileY = 11.4f;
    private bool _hasCameraFocusTarget;
    private float _zoom = 1.15f;
    private bool _cameraInitialized;

    // Optional developer grid overlay (OFF by default per owner redesign spec!)
    public bool ShowTileGridOverlay { get; set; }

    // Touch gesture state
    private float _touchDownX;
    private float _touchDownY;
    private float _lastTouchX;
    private float _lastTouchY;
    private bool _isDragging;
    private bool _wasScaling;

    // Pre-allocated Paint / Rect / Path scratch instances (zero per-frame heap churn!)
    private readonly Paint _bitmapPaint = new(PaintFlags.FilterBitmap | PaintFlags.AntiAlias);
    private readonly Paint _fillPaint = new(PaintFlags.AntiAlias);
    private readonly Paint _strokePaint = new(PaintFlags.AntiAlias);
    private readonly Paint _pathLinePaint = new(PaintFlags.AntiAlias);
    private readonly Paint _labelPaint = new(PaintFlags.AntiAlias) { TextAlign = Paint.Align.Center };
    private readonly Paint _cuePaint = new(PaintFlags.AntiAlias) { TextAlign = Paint.Align.Center };
    private readonly Rect _srcRect = new();
    private readonly RectF _dstRect = new();
    private readonly Rect _worldSrcRect = new();
    private readonly RectF _worldDstRect = new();

    private readonly Color _bgBackdrop = Color.Rgb(34, 44, 34);
    private readonly Color _selectionGold = Color.Rgb(242, 206, 118);
    private readonly Color _gridSubtle = Color.Argb(34, 240, 234, 212);

    public event Action<float, float>? WorldTileTapped;

    public ColonyCanvasView(Context context, StandaloneColonySession session) : base(context)
    {
        _session = session;
        _atlas = new SettlementArtAtlas();
        _scaleDetector = new ScaleGestureDetector(context, this);

        _fillPaint.SetStyle(Paint.Style.Fill);
        _strokePaint.SetStyle(Paint.Style.Stroke);

        _pathLinePaint.SetStyle(Paint.Style.Stroke);
        _pathLinePaint.StrokeWidth = 3.0f;
        _pathLinePaint.Color = Color.Argb(205, 242, 206, 118);
        _pathLinePaint.SetPathEffect(new DashPathEffect([10f, 7f], 0f));

        _labelPaint.Color = Color.Rgb(250, 244, 226);
        _labelPaint.FakeBoldText = true;
        _cuePaint.FakeBoldText = true;
    }

    public void CenterOnSettlement()
    {
        _hasCameraFocusTarget = false;
        _cameraCenterTileX = 14.5f;
        _cameraCenterTileY = 11.4f;
        _cameraTargetTileX = _cameraCenterTileX;
        _cameraTargetTileY = _cameraCenterTileY;

        if (Width > 0 && Height > 0)
        {
            // Responsive intuitive framing for both landscape & portrait screens!
            bool landscape = Width > Height;
            float visibleTilesX = landscape ? 18.0f : 12.2f;
            float visibleTilesY = landscape ? 11.5f : 17.5f;
            float fitZoom = Math.Min(Width / (visibleTilesX * BaseTileSizePx), Height / (visibleTilesY * BaseTileSizePx));
            _zoom = Math.Clamp(fitZoom, 0.85f, 1.65f);
        }
        else
        {
            _zoom = 1.18f;
        }

        Invalidate();
    }

    public void FocusOnWorldTile(float worldTileX, float worldTileY, bool zoomInSlightly = true)
    {
        _cameraTargetTileX = Math.Clamp(worldTileX, 2.5f, _session.World.MapWidth - 2.5f);
        _cameraTargetTileY = Math.Clamp(worldTileY, 2.5f, _session.World.MapHeight - 2.5f);
        _hasCameraFocusTarget = true;
        if (zoomInSlightly && _zoom < 1.25f)
        {
            _zoom = 1.32f;
        }

        Invalidate();
    }

    public bool OnScale(ScaleGestureDetector? detector)
    {
        if (detector is null) return false;
        _wasScaling = true;
        _hasCameraFocusTarget = false;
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
        if (e is null) return false;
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
                        _hasCameraFocusTarget = false;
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
        else if (w > 0 && h > 0 && oldw > 0 && oldh > 0 && ((w > h) != (oldw > oldh)))
        {
            // Re-frame cleanly on portrait <-> landscape orientation change
            CenterOnSettlement();
        }
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        canvas.DrawColor(_bgBackdrop);

        int viewW = Width;
        int viewH = Height;
        if (viewW <= 0 || viewH <= 0)
        {
            return;
        }

        // Smooth camera easing toward Chronicle / Inspector focus target
        if (_hasCameraFocusTarget)
        {
            float dx = _cameraTargetTileX - _cameraCenterTileX;
            float dy = _cameraTargetTileY - _cameraCenterTileY;
            if ((dx * dx) + (dy * dy) < 0.015f)
            {
                _cameraCenterTileX = _cameraTargetTileX;
                _cameraCenterTileY = _cameraTargetTileY;
                _hasCameraFocusTarget = false;
            }
            else
            {
                _cameraCenterTileX += dx * 0.22f;
                _cameraCenterTileY += dy * 0.22f;
            }
        }

        ColonySettlement2D world = _session.World;
        float tilePx = BaseTileSizePx * _zoom;
        float originX = (viewW * 0.5f) - (_cameraCenterTileX * tilePx);
        float originY = (viewH * 0.5f) - (_cameraCenterTileY * tilePx);

        long tick = world.GameTick;
        float pulse = 0.5f + (0.5f * MathF.Sin(tick * 0.16f));
        (_, _, _, float twilight) = ColonyChronicle.ComputeCalendar(tick);

        // 1. Pre-baked illustrated organic terrain + creek + footpaths drawn in ONE fast Bitmap call
        Bitmap worldMap = _atlas.EnsureWorldMapBitmap(world);
        _worldSrcRect.Set(0, 0, worldMap.Width, worldMap.Height);
        _worldDstRect.Set(originX, originY, originX + (world.MapWidth * tilePx), originY + (world.MapHeight * tilePx));
        canvas.DrawBitmap(worldMap, _worldSrcRect, _worldDstRect, _bitmapPaint);

        // Gentle animated creek ripples (only 8 subtle highlights)
        DrawWaterRipples(canvas, world, originX, originY, tilePx, tick);

        // Optional developer tile grid (OFF by default!)
        if (ShowTileGridOverlay)
        {
            DrawOptionalGrid(canvas, world, originX, originY, tilePx, viewW, viewH);
        }

        // 2. Ground-level crop plots first
        DrawCropPlots(canvas, world, originX, originY, tilePx, viewW, viewH);

        // 3. Natural resource nodes (pine/oak trees, limestone boulders, berry thickets)
        DrawResourceNodes(canvas, world, originX, originY, tilePx, viewW, viewH);

        // 4. Differentiated buildings & timber scaffolding blueprints + chimney smoke & hearth flame
        DrawBuildings(canvas, world, originX, originY, tilePx, viewW, viewH, tick, pulse, twilight);

        // 5. Active fires
        DrawFires(canvas, world, originX, originY, tilePx, pulse);

        // 6. Directional human villagers (miniature sprites + tools + physical cargo + urgent glyphs)
        DrawVillagers(canvas, world, originX, originY, tilePx, viewW, viewH, tick, pulse);

        // 7. Perimeter raiders (directional sprites + health bar)
        DrawRaiders(canvas, world, originX, originY, tilePx, pulse);

        // 8. Subtle atmospheric dusk/twilight lighting tint & warm lantern halos (always crisp & legible)
        if (twilight > 0.02f)
        {
            DrawAtmosphericLighting(canvas, world, originX, originY, tilePx, viewW, viewH, twilight, pulse);
        }

        // 9. Contextual selection highlight & walking path preview (ONLY for the selected entity!)
        DrawInspectionHighlight(canvas, world, originX, originY, tilePx, pulse);

        // 10. Subtle warm floating cues (+Wood, +Meals, Built!, Fire Out!)
        DrawFloatingCues(canvas, world, originX, originY, tilePx);
    }

    private void DrawWaterRipples(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx, long tick)
    {
        _strokePaint.Color = Color.Argb(75, 224, 242, 246);
        _strokePaint.StrokeWidth = Math.Max(1.6f, tilePx * 0.04f);
        float drift = ((tick % 36L) / 36.0f) * tilePx;
        for (int ty = 1; ty < world.MapHeight; ty += 3)
        {
            float cx = originX + ((27.5f + (MathF.Sin(ty * 0.35f) * 1.4f)) * tilePx);
            float cy = originY + (ty * tilePx) + drift;
            canvas.DrawLine(cx - (tilePx * 0.25f), cy, cx + (tilePx * 0.18f), cy, _strokePaint);
        }
    }

    private void DrawOptionalGrid(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx, int viewW, int viewH)
    {
        int minTx = Math.Max(0, (int)MathF.Floor(-originX / tilePx));
        int maxTx = Math.Min(world.MapWidth, (int)MathF.Ceiling((viewW - originX) / tilePx));
        int minTy = Math.Max(0, (int)MathF.Floor(-originY / tilePx));
        int maxTy = Math.Min(world.MapHeight, (int)MathF.Ceiling((viewH - originY) / tilePx));

        _strokePaint.Color = _gridSubtle;
        _strokePaint.StrokeWidth = 1.0f;
        for (int tx = minTx; tx <= maxTx; tx++)
        {
            float x = originX + (tx * tilePx);
            canvas.DrawLine(x, originY + (minTy * tilePx), x, originY + (maxTy * tilePx), _strokePaint);
        }

        for (int ty = minTy; ty <= maxTy; ty++)
        {
            float y = originY + (ty * tilePx);
            canvas.DrawLine(originX + (minTx * tilePx), y, originX + (maxTx * tilePx), y, _strokePaint);
        }
    }

    private void DrawCropPlots(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx, int viewW, int viewH)
    {
        IReadOnlyList<Structure2D> list = world.Structures;
        _srcRect.Set(0, 0, SettlementArtAtlas.CropSpritePx, SettlementArtAtlas.CropSpritePx);
        for (int i = 0; i < list.Count; i++)
        {
            Structure2D s = list[i];
            if (s.Kind != StructureKind.CropPlot) continue;

            float px = originX + (s.TileX * tilePx);
            float py = originY + (s.TileY * tilePx);
            if (px < -tilePx || px > viewW + tilePx || py < -tilePx || py > viewH + tilePx) continue;

            int stage = s.GrowthProgress < 0.25f ? 0 : (s.GrowthProgress < 0.58f ? 1 : (s.GrowthProgress < 0.90f ? 2 : 3));
            _dstRect.Set(px, py, px + tilePx, py + tilePx);
            canvas.DrawBitmap(_atlas.CropStages[stage], _srcRect, _dstRect, _bitmapPaint);
        }
    }

    private void DrawResourceNodes(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx, int viewW, int viewH)
    {
        IReadOnlyList<ResourceNode2D> nodes = world.ResourceNodes;
        _srcRect.Set(0, 0, SettlementArtAtlas.StructureSpritePx, SettlementArtAtlas.StructureSpritePx);
        for (int i = 0; i < nodes.Count; i++)
        {
            ResourceNode2D n = nodes[i];
            if (n.RemainingYield <= 0) continue;

            float cx = originX + ((n.TileX + 0.5f) * tilePx);
            float cy = originY + ((n.TileY + 0.5f) * tilePx);
            if (cx < -tilePx * 1.4f || cx > viewW + tilePx * 1.4f || cy < -tilePx * 1.4f || cy > viewH + tilePx * 1.4f) continue;

            float scale = n.Kind == ResourceNodeKind.TimberTree ? 1.38f : 1.08f;
            float half = (tilePx * scale) * 0.5f;
            float yLift = n.Kind == ResourceNodeKind.TimberTree ? tilePx * 0.16f : 0f;
            _dstRect.Set(cx - half, cy - half - yLift, cx + half, cy + half - yLift);

            Bitmap sprite = n.Kind switch
            {
                ResourceNodeKind.TimberTree => (n.Id & 1) == 0 ? _atlas.PineTreeSprite : _atlas.OakTreeSprite,
                ResourceNodeKind.StoneBoulder => (n.Id & 1) == 0 ? _atlas.BoulderSpriteA : _atlas.BoulderSpriteB,
                _ => _atlas.BerryBushSprite,
            };
            canvas.DrawBitmap(sprite, _srcRect, _dstRect, _bitmapPaint);
        }
    }

    private void DrawBuildings(
        Canvas canvas,
        ColonySettlement2D world,
        float originX,
        float originY,
        float tilePx,
        int viewW,
        int viewH,
        long tick,
        float pulse,
        float twilight)
    {
        IReadOnlyList<Structure2D> list = world.Structures;
        _srcRect.Set(0, 0, SettlementArtAtlas.StructureSpritePx, SettlementArtAtlas.StructureSpritePx);

        for (int i = 0; i < list.Count; i++)
        {
            Structure2D s = list[i];
            if (s.Kind == StructureKind.CropPlot) continue;

            float cx = originX + ((s.TileX + 0.5f) * tilePx);
            float cy = originY + ((s.TileY + 0.5f) * tilePx);
            if (cx < -tilePx * 1.5f || cx > viewW + tilePx * 1.5f || cy < -tilePx * 1.5f || cy > viewH + tilePx * 1.5f) continue;

            float scale = s.Kind == StructureKind.Watchtower ? 1.32f : 1.24f;
            float half = (tilePx * scale) * 0.5f;
            float yLift = tilePx * 0.10f;
            _dstRect.Set(cx - half, cy - half - yLift, cx + half, cy + half - yLift);

            if (s.IsBlueprint)
            {
                int stage = s.BuildProgress < 0.34f ? 0 : (s.BuildProgress < 0.68f ? 1 : 2);
                canvas.DrawBitmap(_atlas.BlueprintStages[stage], _srcRect, _dstRect, _bitmapPaint);

                // Subtle warm cream construction progress bar tucked cleanly below foundation
                float barW = tilePx * 0.86f;
                float barH = Math.Max(4.5f, tilePx * 0.09f);
                float barY = cy + (tilePx * 0.44f);
                _fillPaint.Color = Color.Argb(185, 28, 24, 20);
                canvas.DrawRoundRect(new RectF(cx - (barW * 0.5f), barY, cx + (barW * 0.5f), barY + barH), 3f, 3f, _fillPaint);
                _fillPaint.Color = _selectionGold;
                canvas.DrawRoundRect(new RectF(cx - (barW * 0.5f), barY, cx - (barW * 0.5f) + (barW * Math.Clamp(s.BuildProgress, 0.04f, 1f)), barY + barH), 3f, 3f, _fillPaint);
                continue;
            }

            Bitmap sprite = s.Kind switch
            {
                StructureKind.StockpileDepot => _atlas.StockpileSprite,
                StructureKind.HearthKitchen => _atlas.HearthSprite,
                StructureKind.ShelterCabin => _atlas.CabinSprite,
                StructureKind.MedicalTent => _atlas.MedicalTentSprite,
                _ => _atlas.WatchtowerSprite,
            };
            canvas.DrawBitmap(sprite, _srcRect, _dstRect, _bitmapPaint);

            // Animated warm hearth flame & rising gentle woodsmoke wisps
            if (s.Kind == StructureKind.HearthKitchen)
            {
                _fillPaint.Color = Color.Argb((int)(42 + (32 * pulse) + (twilight * 75)), 255, 168, 66);
                canvas.DrawCircle(cx, cy - (tilePx * 0.06f), tilePx * (0.68f + (0.08f * pulse)), _fillPaint);
                _fillPaint.Color = Color.Rgb(250, 146, 48);
                canvas.DrawCircle(cx, cy - (tilePx * 0.04f), tilePx * (0.14f + (0.04f * pulse)), _fillPaint);
                DrawSmokePuffs(canvas, cx, cy - (tilePx * 0.22f), tilePx, tick, seedOffset: 0);
            }
            else if (s.Kind == StructureKind.ShelterCabin)
            {
                DrawSmokePuffs(canvas, cx + (tilePx * 0.24f), cy - (tilePx * 0.46f), tilePx * 0.72f, tick, seedOffset: s.Id * 17);
            }
        }
    }

    private void DrawSmokePuffs(Canvas canvas, float baseX, float baseY, float tilePx, long tick, int seedOffset)
    {
        for (int p = 0; p < 2; p++)
        {
            float phase = (((tick + seedOffset + (p * 30L)) % 60L) / 60.0f);
            float sx = baseX + (MathF.Sin((phase * 4.5f) + p) * tilePx * 0.08f);
            float sy = baseY - (phase * tilePx * 0.58f);
            int alpha = (int)((1.0f - phase) * 82.0f);
            _fillPaint.Color = Color.Argb(alpha, 232, 228, 218);
            canvas.DrawCircle(sx, sy, tilePx * (0.06f + (phase * 0.10f)), _fillPaint);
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
            float r = tilePx * (0.34f + (0.09f * pulse)) * Math.Clamp(f.Intensity, 0.5f, 1.3f);

            _fillPaint.Color = Color.Argb(85, 238, 92, 34);
            canvas.DrawCircle(cx, cy, r * 1.55f, _fillPaint);
            _fillPaint.Color = Color.Rgb(234, 102, 34);
            canvas.DrawCircle(cx, cy, r, _fillPaint);
            _fillPaint.Color = Color.Rgb(255, 224, 96);
            canvas.DrawCircle(cx, cy - (r * 0.14f), r * 0.50f, _fillPaint);
        }
    }

    private void DrawVillagers(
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
        _srcRect.Set(0, 0, SettlementArtAtlas.VillagerSpritePx, SettlementArtAtlas.VillagerSpritePx);

        for (int i = 0; i < pawns.Count; i++)
        {
            Inhabitant2D p = pawns[i];
            if (!p.IsLiving) continue;

            float cx = originX + (p.X * tilePx);
            float cy = originY + (p.Y * tilePx);
            if (cx < -tilePx || cx > viewW + tilePx || cy < -tilePx || cy > viewH + tilePx) continue;

            bool facingLeft = p.FacingX < -0.05f;
            bool isMovingOrWorking = p.Activity != InhabitantActivity.Idle && p.Activity != InhabitantActivity.Resting;
            int animFrame = !isMovingOrWorking ? 0 : (((int)((tick / 7L) + p.PawnId) % 2) + 1);

            float size = tilePx * 0.92f;
            float half = size * 0.5f;
            _dstRect.Set(cx - half, cy - (size * 0.66f), cx + half, cy + (size * 0.34f));

            // Urgent bleeding pulse ring (only when critically wounded!)
            if (p.IsBleedingCritically)
            {
                _strokePaint.Color = Color.Argb((int)(150 + (100 * pulse)), 222, 62, 58);
                _strokePaint.StrokeWidth = 3.2f;
                canvas.DrawCircle(cx, cy - (size * 0.10f), size * 0.44f, _strokePaint);
            }

            Bitmap sprite = _atlas.GetVillagerSprite(p.RoleColorIndex, facingLeft, animFrame);
            canvas.DrawBitmap(sprite, _srcRect, _dstRect, _bitmapPaint);

            // Visible carried physical cargo (wood bundle / stone block / food basket)
            float dirSign = facingLeft ? -1.0f : 1.0f;
            if (p.CarriedCargo != CargoKind.None && p.CarriedAmount > 0)
            {
                float hx = cx + (dirSign * size * 0.24f);
                float hy = cy - (size * 0.14f);
                if (p.CarriedCargo == CargoKind.Wood)
                {
                    _fillPaint.Color = Color.Rgb(142, 92, 52);
                    canvas.DrawRoundRect(new RectF(hx - (size * 0.14f), hy - (size * 0.08f), hx + (size * 0.14f), hy + (size * 0.08f)), 2f, 2f, _fillPaint);
                }
                else if (p.CarriedCargo == CargoKind.Stone)
                {
                    _fillPaint.Color = Color.Rgb(186, 192, 188);
                    canvas.DrawRoundRect(new RectF(hx - (size * 0.11f), hy - (size * 0.10f), hx + (size * 0.11f), hy + (size * 0.08f)), 2f, 2f, _fillPaint);
                }
                else
                {
                    _fillPaint.Color = Color.Rgb(218, 174, 86);
                    canvas.DrawCircle(hx, hy, size * 0.10f, _fillPaint);
                }
            }
            else if (isMovingOrWorking)
            {
                // Animated miniature work tool swing when actively chopping / mining / building / extinguishing
                DrawWorkToolEffect(canvas, p, cx, cy, size, dirSign, animFrame);
            }

            // Show name tag ONLY for selected villager (keeps the settlement clean & readable!)
            bool isSelected = _session.ActiveInspection.Kind == InspectionTargetKind.Inhabitant &&
                              _session.ActiveInspection.EntityId == p.PawnId;
            if (isSelected)
            {
                _labelPaint.TextSize = Math.Clamp(tilePx * 0.26f, 13f, 20f);
                string name = p.GetLocalizedName(_session.Localization.CurrentLanguageCode);
                float padX = _labelPaint.MeasureText(name) * 0.5f + 10f;
                float ly = cy + (size * 0.46f);
                _fillPaint.Color = Color.Argb(195, 24, 30, 24);
                canvas.DrawRoundRect(new RectF(cx - padX, ly - _labelPaint.TextSize - 2f, cx + padX, ly + 6f), 6f, 6f, _fillPaint);
                canvas.DrawText(name, cx, ly, _labelPaint);
            }
        }
    }

    private void DrawWorkToolEffect(Canvas canvas, Inhabitant2D p, float cx, float cy, float size, float dirSign, int animFrame)
    {
        float swing = animFrame == 1 ? -0.14f : 0.12f;
        float tx = cx + (dirSign * size * 0.28f);
        float ty = cy - (size * (0.18f + swing));

        if (p.Activity is InhabitantActivity.ChoppingWood or InhabitantActivity.MiningStone or InhabitantActivity.Building)
        {
            _strokePaint.Color = Color.Rgb(126, 86, 52);
            _strokePaint.StrokeWidth = Math.Max(2.2f, size * 0.045f);
            canvas.DrawLine(cx + (dirSign * size * 0.10f), cy - (size * 0.12f), tx, ty, _strokePaint);
            _fillPaint.Color = p.Activity == InhabitantActivity.Building ? Color.Rgb(166, 124, 72) : Color.Rgb(196, 202, 208);
            canvas.DrawCircle(tx, ty, size * 0.065f, _fillPaint);
        }
        else if (p.Activity == InhabitantActivity.ExtinguishingFire)
        {
            _fillPaint.Color = Color.Argb(195, 118, 208, 238);
            canvas.DrawCircle(tx, ty, size * 0.07f, _fillPaint);
            canvas.DrawCircle(tx + (dirSign * size * 0.08f), ty + (size * 0.05f), size * 0.045f, _fillPaint);
        }
        else if (p.Activity == InhabitantActivity.TendingWounded)
        {
            _fillPaint.Color = Color.Rgb(124, 198, 128);
            canvas.DrawCircle(cx, cy - (size * 0.68f), size * 0.08f, _fillPaint);
        }
    }

    private void DrawRaiders(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx, float pulse)
    {
        IReadOnlyList<Raider2D> raiders = world.Raiders;
        _srcRect.Set(0, 0, SettlementArtAtlas.VillagerSpritePx, SettlementArtAtlas.VillagerSpritePx);
        for (int i = 0; i < raiders.Count; i++)
        {
            Raider2D r = raiders[i];
            float cx = originX + (r.X * tilePx);
            float cy = originY + (r.Y * tilePx);
            float size = tilePx * 0.96f;
            float half = size * 0.5f;

            // Subtle hostile warning ring
            _strokePaint.Color = Color.Argb((int)(120 + (85 * pulse)), 214, 62, 58);
            _strokePaint.StrokeWidth = 2.6f;
            canvas.DrawCircle(cx, cy - (size * 0.08f), size * 0.44f, _strokePaint);

            bool facingLeft = r.TargetX < r.X;
            int frame = (int)((world.GameTick / 8L) + r.Id) & 1;
            _dstRect.Set(cx - half, cy - (size * 0.66f), cx + half, cy + (size * 0.34f));
            canvas.DrawBitmap(_atlas.GetRaiderSprite(facingLeft, frame), _srcRect, _dstRect, _bitmapPaint);

            // Compact health bar
            float barW = tilePx * 0.64f;
            float barY = cy - (size * 0.72f);
            _fillPaint.Color = Color.Argb(190, 26, 20, 20);
            canvas.DrawRect(cx - (barW * 0.5f), barY, cx + (barW * 0.5f), barY + 5f, _fillPaint);
            _fillPaint.Color = Color.Rgb(218, 66, 62);
            canvas.DrawRect(cx - (barW * 0.5f), barY, cx - (barW * 0.5f) + (barW * Math.Clamp(r.Health, 0f, 1f)), barY + 5f, _fillPaint);
        }
    }

    private void DrawAtmosphericLighting(
        Canvas canvas,
        ColonySettlement2D world,
        float originX,
        float originY,
        float tilePx,
        int viewW,
        int viewH,
        float twilight,
        float pulse)
    {
        // Gentle cool evening/twilight tint (capped softly so map always stays vivid & readable)
        int tintAlpha = Math.Clamp((int)(twilight * 115f), 0, 48);
        _fillPaint.Color = Color.Argb(tintAlpha, 22, 32, 54);
        canvas.DrawRect(0f, 0f, viewW, viewH, _fillPaint);

        // Warm golden lantern glow halos around built hearth, cabins & watchtowers
        IReadOnlyList<Structure2D> list = world.Structures;
        for (int i = 0; i < list.Count; i++)
        {
            Structure2D s = list[i];
            if (s.IsBlueprint || s.Kind is StructureKind.CropPlot or StructureKind.StockpileDepot) continue;

            float cx = originX + ((s.TileX + 0.5f) * tilePx);
            float cy = originY + ((s.TileY + 0.5f) * tilePx);
            float r = tilePx * (s.Kind == StructureKind.HearthKitchen ? 1.45f : 0.92f) * (0.96f + (0.06f * pulse));
            _fillPaint.Color = Color.Argb((int)(twilight * 85f), 255, 198, 102);
            canvas.DrawCircle(cx, cy, r, _fillPaint);
        }
    }

    private void DrawInspectionHighlight(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx, float pulse)
    {
        SettlementInspectionTarget target = _session.ActiveInspection;
        if (target.Kind == InspectionTargetKind.None) return;

        float cx = target.WorldX;
        float cy = target.WorldY;
        float? pathToX = null;
        float? pathToY = null;

        if (target.Kind == InspectionTargetKind.Inhabitant)
        {
            Inhabitant2D? pawn = world.FindInhabitantById(target.EntityId);
            if (pawn is null) return;
            cx = pawn.X;
            cy = pawn.Y;
            pathToX = pawn.TargetX;
            pathToY = pawn.TargetY;
        }
        else if (target.Kind == InspectionTargetKind.Raider)
        {
            Raider2D? raider = world.FindRaiderById(target.EntityId);
            if (raider is null) return;
            cx = raider.X;
            cy = raider.Y;
            pathToX = raider.TargetX;
            pathToY = raider.TargetY;
        }

        float sx = originX + (cx * tilePx);
        float sy = originY + (cy * tilePx);

        if (pathToX.HasValue && pathToY.HasValue)
        {
            float tx = originX + (pathToX.Value * tilePx);
            float ty = originY + (pathToY.Value * tilePx);
            canvas.DrawLine(sx, sy, tx, ty, _pathLinePaint);
            _fillPaint.Color = _selectionGold;
            canvas.DrawCircle(tx, ty, 5.5f, _fillPaint);
        }

        _strokePaint.Color = _selectionGold;
        _strokePaint.StrokeWidth = 3.5f;
        canvas.DrawCircle(sx, sy, tilePx * (0.50f + (0.06f * pulse)), _strokePaint);
    }

    private void DrawFloatingCues(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx)
    {
        ReadOnlySpan<FloatingCue2D> cues = world.FloatingCues;
        _cuePaint.TextSize = Math.Clamp(tilePx * 0.25f, 13f, 19f);
        for (int i = 0; i < cues.Length; i++)
        {
            ref readonly FloatingCue2D cue = ref cues[i];
            if (!cue.Active || string.IsNullOrEmpty(cue.LabelKey)) continue;

            float sx = originX + (cue.WorldX * tilePx);
            float sy = originY + (cue.WorldY * tilePx) - (tilePx * 0.35f);
            int alpha = Math.Clamp(cue.RemainingTicks * 7, 0, 235);
            string text = cue.NumericAmount > 1
                ? $"{_session.Localization.T(cue.LabelKey)} ({cue.NumericAmount})"
                : _session.Localization.T(cue.LabelKey);

            // Soft shadow behind cue for legibility on sunlit grass
            _cuePaint.Color = Color.Argb((int)(alpha * 0.72f), 20, 24, 18);
            canvas.DrawText(text, sx + 1.5f, sy + 1.5f, _cuePaint);

            int rgb = unchecked((int)(cue.ColorArgb & 0x00FFFFFFU));
            _cuePaint.Color = Color.Argb(alpha, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _atlas.Dispose();
        }

        base.Dispose(disposing);
    }
}
