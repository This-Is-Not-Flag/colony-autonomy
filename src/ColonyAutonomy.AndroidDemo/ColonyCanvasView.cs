using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Views;
using ColonyAutonomy.Simulation2D;

namespace ColonyAutonomy.AndroidDemo;

/// <summary>
/// Illustrated top-down miniature settlement renderer backed by <see cref="SettlementArtAtlas"/>:
/// draws the pre-baked ARGB_8888 valley map, depleted vs. regrowing natural resources, 4 crop stages,
/// 6 differentiated structures with progress-linked scaffolding, 6 distinct layered pioneers with live
/// task poses, actual A* navigation path polylines, smooth camera focus &amp; follow-person tracking.
/// </summary>
public sealed class ColonyCanvasView : View, ScaleGestureDetector.IOnScaleGestureListener
{
    private const float BaseTileSizePx = 64.0f;
    private const float MinZoom = 0.45f;
    private const float MaxZoom = 2.65f;

    private readonly StandaloneColonySession _session;
    private readonly SettlementArtAtlas _atlas;
    private readonly ScaleGestureDetector _scaleDetector;

    private float _cameraCenterTileX = 22.0f;
    private float _cameraCenterTileY = 19.0f;
    private float _cameraTargetTileX = 22.0f;
    private float _cameraTargetTileY = 19.0f;
    private bool _hasCameraFocusTarget;
    private int _followPawnId = -1;
    private float _zoom = 1.15f;
    private bool _cameraInitialized;
    private bool _hasStartupCameraOverride;
    private int _insetTopPx;
    private int _insetBottomPx;
    private int _insetRightPx;
    private bool _hasOffscreenCrisisPill;
    private float _offscreenCrisisWorldX;
    private float _offscreenCrisisWorldY;
    private readonly RectF _offscreenPillRect = new();

    public bool ShowTileGridOverlay { get; set; }
    public int FollowPawnId => _followPawnId;
    public float CurrentZoom => _zoom;

    private float _touchDownX;
    private float _touchDownY;
    private float _lastTouchX;
    private float _lastTouchY;
    private bool _isDragging;
    private bool _wasScaling;

    // Pre-allocated Paint / Rect / Path scratch instances (zero per-frame heap churn)
    private readonly Paint _bitmapPaint = new(PaintFlags.FilterBitmap | PaintFlags.AntiAlias);
    private readonly Paint _fillPaint = new(PaintFlags.AntiAlias);
    private readonly Paint _strokePaint = new(PaintFlags.AntiAlias);
    private readonly Paint _pathLinePaint = new(PaintFlags.AntiAlias);
    private readonly Paint _pathOutlinePaint = new(PaintFlags.AntiAlias);
    private readonly DashPathEffect _pathDashEffect = new([12f, 7f], 0f);
    private readonly Paint _labelPaint = new(PaintFlags.AntiAlias) { TextAlign = Paint.Align.Center };
    private readonly Paint _cuePaint = new(PaintFlags.AntiAlias) { TextAlign = Paint.Align.Center };
    private readonly Path _waypointPathScratch = new();
    private readonly Rect _srcRect = new();
    private readonly RectF _dstRect = new();
    private readonly Rect _worldSrcRect = new();
    private readonly RectF _worldDstRect = new();
    private readonly RectF _barRectScratch = new();

    private readonly Color _bgBackdrop = Color.Rgb(34, 44, 34);
    private readonly Color _selectionGold = Color.Rgb(242, 206, 118);
    private readonly Color _gridSubtle = Color.Argb(34, 240, 234, 212);

    public event Action<float, float>? WorldTileTapped;
    public event Action? FollowReleased;

    public ColonyCanvasView(Context context, StandaloneColonySession session) : base(context)
    {
        _session = session;
        _atlas = new SettlementArtAtlas();
        _scaleDetector = new ScaleGestureDetector(context, this);

        _fillPaint.SetStyle(Paint.Style.Fill);
        _strokePaint.SetStyle(Paint.Style.Stroke);

        _pathOutlinePaint.SetStyle(Paint.Style.Stroke);
        _pathOutlinePaint.StrokeWidth = 6.2f;
        _pathOutlinePaint.StrokeCap = Paint.Cap.Round;
        _pathOutlinePaint.StrokeJoin = Paint.Join.Round;
        _pathOutlinePaint.Color = Color.Argb(185, 22, 26, 20);

        _pathLinePaint.SetStyle(Paint.Style.Stroke);
        _pathLinePaint.StrokeWidth = 3.4f;
        _pathLinePaint.StrokeCap = Paint.Cap.Round;
        _pathLinePaint.StrokeJoin = Paint.Join.Round;
        _pathLinePaint.Color = Color.Argb(245, 248, 214, 116);
        _pathLinePaint.SetPathEffect(_pathDashEffect);

        _labelPaint.Color = Color.Rgb(250, 244, 226);
        _labelPaint.FakeBoldText = true;
        _cuePaint.FakeBoldText = true;
    }

    public void CenterOnSettlement()
    {
        StopFollowing(notify: true);
        _hasCameraFocusTarget = false;
        _cameraCenterTileX = _session.World.SettlementCenterX;
        _cameraCenterTileY = _session.World.SettlementCenterY;
        _cameraTargetTileX = _cameraCenterTileX;
        _cameraTargetTileY = _cameraCenterTileY;

        if (Width > 0 && Height > 0)
        {
            bool landscape = Width > Height;
            float visibleTilesX = landscape ? 23.0f : 15.6f;
            float visibleTilesY = landscape ? 14.0f : 21.5f;
            float fitZoom = Math.Min(Width / (visibleTilesX * BaseTileSizePx), Height / (visibleTilesY * BaseTileSizePx));
            _zoom = Math.Clamp(fitZoom, 0.72f, 1.55f);
        }
        else
        {
            _zoom = 1.05f;
        }

        Invalidate();
    }

    /// <summary>Sets occluded UI margins so followed/focused targets stay centered in the open canvas above cards/sheets.</summary>
    public void SetActiveViewportInsets(int topPx, int bottomPx, int rightPx)
    {
        int t = Math.Max(0, topPx);
        int b = Math.Max(0, bottomPx);
        int r = Math.Max(0, rightPx);
        if (_insetTopPx == t && _insetBottomPx == b && _insetRightPx == r) return;
        _insetTopPx = t;
        _insetBottomPx = b;
        _insetRightPx = r;
        Invalidate();
    }

    public void SetZoomImmediate(float zoom)
    {
        _zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        if (!_cameraInitialized)
        {
            _hasStartupCameraOverride = true;
            _cameraCenterTileX = _session.World.SettlementCenterX;
            _cameraCenterTileY = _session.World.SettlementCenterY;
            _cameraTargetTileX = _cameraCenterTileX;
            _cameraTargetTileY = _cameraCenterTileY;
        }
        Invalidate();
    }

    public void FocusOnWorldTile(float worldTileX, float worldTileY, bool zoomInSlightly = true)
    {
        StopFollowing(notify: true);
        _cameraTargetTileX = Math.Clamp(worldTileX, 2.5f, _session.World.MapWidth - 2.5f);
        _cameraTargetTileY = Math.Clamp(worldTileY, 2.5f, _session.World.MapHeight - 2.5f);
        _hasCameraFocusTarget = true;
        if (!_cameraInitialized)
        {
            _hasStartupCameraOverride = true;
            _cameraCenterTileX = _cameraTargetTileX;
            _cameraCenterTileY = _cameraTargetTileY;
        }
        if (zoomInSlightly && _zoom < 1.25f)
        {
            _zoom = 1.32f;
        }

        Invalidate();
    }

    public void FollowPawn(int pawnId, bool zoomIn = true)
    {
        _followPawnId = pawnId;
        _hasCameraFocusTarget = false;
        if (!_cameraInitialized)
        {
            _hasStartupCameraOverride = true;
            Inhabitant2D? p = _session.World.FindInhabitantById(pawnId);
            if (p is not null)
            {
                _cameraCenterTileX = p.X;
                _cameraCenterTileY = p.Y;
            }
        }
        if (zoomIn && _zoom < 1.35f)
        {
            _zoom = 1.48f;
        }

        Invalidate();
    }

    public void StopFollowing(bool notify = false)
    {
        if (_followPawnId >= 0)
        {
            _followPawnId = -1;
            if (notify) FollowReleased?.Invoke();
        }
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
                        StopFollowing(notify: true);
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
                    float ux = e.GetX();
                    float uy = e.GetY();
                    if (_hasOffscreenCrisisPill && _offscreenPillRect.Contains(ux, uy))
                    {
                        FocusOnWorldTile(_offscreenCrisisWorldX, _offscreenCrisisWorldY, zoomInSlightly: true);
                        return true;
                    }

                    ScreenToWorldTile(ux, uy, out float wx, out float wy);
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
            if (!_hasStartupCameraOverride)
            {
                CenterOnSettlement();
            }
        }
        // Preserve player camera pan, zoom, and follow target across orientation changes!
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        canvas.DrawColor(_bgBackdrop);

        int viewW = Width;
        int viewH = Height;
        if (viewW <= 0 || viewH <= 0) return;

        ColonySettlement2D world = _session.World;

        // Live Follow-Camera tracking (auto-releases cleanly if followed villager dies)
        if (_followPawnId >= 0)
        {
            Inhabitant2D? followed = world.FindInhabitantById(_followPawnId);
            if (followed is not null && followed.IsLiving)
            {
                _cameraCenterTileX += (followed.X - _cameraCenterTileX) * 0.20f;
                _cameraCenterTileY += (followed.Y - _cameraCenterTileY) * 0.20f;
            }
            else
            {
                StopFollowing(notify: true);
            }
        }
        else if (_hasCameraFocusTarget)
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

        float tilePx = BaseTileSizePx * _zoom;
        float visibleW = Math.Max(120f, viewW - _insetRightPx);
        float visibleH = Math.Max(120f, viewH - _insetTopPx - _insetBottomPx);
        float originX = (visibleW * 0.5f) - (_cameraCenterTileX * tilePx);
        float originY = _insetTopPx + (visibleH * 0.5f) - (_cameraCenterTileY * tilePx);

        long tick = world.GameTick;
        float pulse = 0.5f + (0.5f * MathF.Sin(tick * 0.16f));
        (_, _, _, float twilight) = ColonyChronicle.ComputeCalendar(tick);

        // 1. Pre-baked illustrated valley map drawn in one fast Bitmap call
        Bitmap worldMap = _atlas.EnsureWorldMapBitmap(world);
        _worldSrcRect.Set(0, 0, worldMap.Width, worldMap.Height);
        _worldDstRect.Set(originX, originY, originX + (world.MapWidth * tilePx), originY + (world.MapHeight * tilePx));
        canvas.DrawBitmap(worldMap, _worldSrcRect, _worldDstRect, _bitmapPaint);

        DrawWaterRipples(canvas, world, originX, originY, tilePx, tick);

        if (ShowTileGridOverlay)
        {
            DrawOptionalGrid(canvas, world, originX, originY, tilePx, viewW, viewH);
        }

        // 2. Ground-level crop plots
        DrawCropPlots(canvas, world, originX, originY, tilePx, viewW, viewH);

        // 3. Natural resource nodes (intact AND depleted stumps/quarries/picked bushes!)
        DrawResourceNodes(canvas, world, originX, originY, tilePx, viewW, viewH);

        // 4. Differentiated buildings & progress-linked scaffolding blueprints
        DrawBuildings(canvas, world, originX, originY, tilePx, viewW, viewH, tick, pulse, twilight);

        // 5. Active fires
        DrawFires(canvas, world, originX, originY, tilePx, pulse);

        // 6. Selected villager live A* path UNDER characters so sprites stand cleanly on top of path lines
        DrawSelectedNavigationPath(canvas, world, originX, originY, tilePx);

        // 7. Layered directional villagers with tools, physical cargo, rest/social/urgent indicators
        DrawVillagers(canvas, world, originX, originY, tilePx, viewW, viewH, tick, pulse);

        // 8. Perimeter raiders
        DrawRaiders(canvas, world, originX, originY, tilePx, pulse);

        // 9. Atmospheric dusk/twilight & warm lantern halos
        if (twilight > 0.02f)
        {
            DrawAtmosphericLighting(canvas, world, originX, originY, tilePx, viewW, viewH, twilight, pulse);
        }

        // 10. Selection halo
        DrawInspectionHalo(canvas, world, originX, originY, tilePx, pulse);

        // 11. Floating cues
        DrawFloatingCues(canvas, world, originX, originY, tilePx);
        DrawOffscreenCrisisIndicator(canvas, world, originX, originY, tilePx, viewW, viewH, pulse);
    }

    private void DrawOffscreenCrisisIndicator(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx, int viewW, int viewH, float pulse)
    {
        _hasOffscreenCrisisPill = false;
        float bestDistSq = float.MaxValue;
        float targetWX = 0f;
        float targetWY = 0f;
        float pad = 28f;
        float minVisX = pad;
        float maxVisX = Math.Max(pad + 60f, viewW - _insetRightPx - pad);
        float minVisY = _insetTopPx + pad;
        float maxVisY = Math.Max(minVisY + 60f, viewH - _insetBottomPx - pad);

        for (int i = 0; i < world.Fires.Count; i++)
        {
            FireHazard2D f = world.Fires[i];
            float sx = originX + ((f.TileX + 0.5f) * tilePx);
            float sy = originY + ((f.TileY + 0.5f) * tilePx);
            if (sx >= minVisX && sx <= maxVisX && sy >= minVisY && sy <= maxVisY) continue;
            float d2 = ((f.TileX + 0.5f - _cameraCenterTileX) * (f.TileX + 0.5f - _cameraCenterTileX)) +
                       ((f.TileY + 0.5f - _cameraCenterTileY) * (f.TileY + 0.5f - _cameraCenterTileY));
            if (d2 < bestDistSq) { bestDistSq = d2; targetWX = f.TileX + 0.5f; targetWY = f.TileY + 0.5f; _hasOffscreenCrisisPill = true; }
        }

        for (int i = 0; i < world.Raiders.Count; i++)
        {
            Raider2D r = world.Raiders[i];
            float sx = originX + (r.X * tilePx);
            float sy = originY + (r.Y * tilePx);
            if (sx >= minVisX && sx <= maxVisX && sy >= minVisY && sy <= maxVisY) continue;
            float d2 = ((r.X - _cameraCenterTileX) * (r.X - _cameraCenterTileX)) +
                       ((r.Y - _cameraCenterTileY) * (r.Y - _cameraCenterTileY));
            if (d2 < bestDistSq) { bestDistSq = d2; targetWX = r.X; targetWY = r.Y; _hasOffscreenCrisisPill = true; }
        }

        if (!_hasOffscreenCrisisPill) return;
        _offscreenCrisisWorldX = targetWX;
        _offscreenCrisisWorldY = targetWY;

        float tx = originX + (targetWX * tilePx);
        float ty = originY + (targetWY * tilePx);
        string arrow = tx < minVisX ? "◀ " : (tx > maxVisX ? " ▶" : (ty < minVisY ? "▲ " : "▼ "));
        string label = tx > maxVisX
            ? $"{_session.Localization.T("CA.Demo.Hud.OffscreenCrisis")}{arrow}"
            : $"{arrow}{_session.Localization.T("CA.Demo.Hud.OffscreenCrisis")}";

        float density = Resources?.DisplayMetrics?.Density ?? 2.5f;
        _cuePaint.TextSize = Math.Max(26f, 12.5f * density);
        float pillW = _cuePaint.MeasureText(label) + (28f * density);
        float pillH = Math.Max(54f, 48f * density);
        float px = Math.Clamp(tx - (pillW * 0.5f), minVisX, Math.Max(minVisX, maxVisX - pillW));
        float py = Math.Clamp(ty - (pillH * 0.5f), minVisY, Math.Max(minVisY, maxVisY - pillH));
        _offscreenPillRect.Set(px, py, px + pillW, py + pillH);

        float cornerR = pillH * 0.42f;
        _fillPaint.Color = Color.Argb((int)(215 + (35 * pulse)), 176, 42, 38);
        canvas.DrawRoundRect(_offscreenPillRect, cornerR, cornerR, _fillPaint);
        _strokePaint.Color = Color.Rgb(252, 220, 146);
        _strokePaint.StrokeWidth = Math.Max(2.6f, 1.4f * density);
        canvas.DrawRoundRect(_offscreenPillRect, cornerR, cornerR, _strokePaint);
        _cuePaint.Color = Color.Rgb(255, 250, 240);
        canvas.DrawText(label, _offscreenPillRect.CenterX(), _offscreenPillRect.CenterY() + (_cuePaint.TextSize * 0.35f), _cuePaint);
    }

    private void DrawWaterRipples(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx, long tick)
    {
        _strokePaint.Color = Color.Argb(75, 224, 242, 246);
        _strokePaint.StrokeWidth = Math.Max(1.6f, tilePx * 0.04f);
        float drift = ((tick % 36L) / 36.0f) * tilePx;
        for (int ty = 1; ty < world.MapHeight; ty += 3)
        {
            float cx = originX + ((world.GetCreekCenterTileX(ty) + 0.5f) * tilePx);
            float cy = originY + (ty * tilePx) + drift;
            canvas.DrawLine(cx - (tilePx * 0.24f), cy, cx + (tilePx * 0.18f), cy, _strokePaint);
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

            int stage = !s.IsSown ? 0 : (s.GrowthProgress < 0.30f ? 1 : (s.GrowthProgress < 0.90f ? 2 : 3));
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
            float cx = originX + ((n.TileX + 0.5f) * tilePx);
            float cy = originY + ((n.TileY + 0.5f) * tilePx);
            if (cx < -tilePx * 1.4f || cx > viewW + tilePx * 1.4f || cy < -tilePx * 1.4f || cy > viewH + tilePx * 1.4f) continue;

            bool depleted = n.RemainingYield <= 0;
            float scale = (!depleted && n.Kind == ResourceNodeKind.TimberTree) ? 1.38f : 1.06f;
            float half = (tilePx * scale) * 0.5f;
            float yLift = (!depleted && n.Kind == ResourceNodeKind.TimberTree) ? tilePx * 0.16f : 0f;
            _dstRect.Set(cx - half, cy - half - yLift, cx + half, cy + half - yLift);

            Bitmap sprite;
            if (depleted)
            {
                sprite = n.Kind switch
                {
                    ResourceNodeKind.TimberTree => n.RegrowthProgress >= 0.45f ? _atlas.SaplingSprite : _atlas.TreeStumpSprite,
                    ResourceNodeKind.StoneBoulder => _atlas.DepletedQuarrySprite,
                    _ => _atlas.PickedBerryBushSprite,
                };
            }
            else
            {
                sprite = n.Kind switch
                {
                    ResourceNodeKind.TimberTree => (n.Id & 1) == 0 ? _atlas.PineTreeSprite : _atlas.OakTreeSprite,
                    ResourceNodeKind.StoneBoulder => (n.Id & 1) == 0 ? _atlas.BoulderSpriteA : _atlas.BoulderSpriteB,
                    _ => _atlas.BerryBushSprite,
                };
            }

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
                int stage = !s.HasAllMaterialsDelivered ? 0 : (s.BuildProgress < 0.50f ? 1 : 2);
                canvas.DrawBitmap(_atlas.BlueprintStages[stage], _srcRect, _dstRect, _bitmapPaint);

                float barW = tilePx * 0.88f;
                float barH = Math.Max(4.5f, tilePx * 0.09f);
                float barY = cy + (tilePx * 0.44f);
                float visualPct = s.HasAllMaterialsDelivered
                    ? Math.Clamp(s.BuildProgress, 0.08f, 1.0f)
                    : Math.Clamp((s.DeliveredWood + s.DeliveredStone) / (float)Math.Max(1, s.RequiredWood + s.RequiredStone), 0.05f, 1.0f);
                _fillPaint.Color = Color.Argb(185, 28, 24, 20);
                _barRectScratch.Set(cx - (barW * 0.5f), barY, cx + (barW * 0.5f), barY + barH);
                canvas.DrawRoundRect(_barRectScratch, 3f, 3f, _fillPaint);
                _fillPaint.Color = s.HasAllMaterialsDelivered ? _selectionGold : Color.Rgb(126, 178, 120);
                _barRectScratch.Set(cx - (barW * 0.5f), barY, cx - (barW * 0.5f) + (barW * visualPct), barY + barH);
                canvas.DrawRoundRect(_barRectScratch, 3f, 3f, _fillPaint);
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

    /// <summary>Draws the actual A* navigation path polyline for the selected/followed villager (never a fake straight line across obstacles).</summary>
    private void DrawSelectedNavigationPath(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx)
    {
        int pawnId = _session.ActiveInspection.Kind == InspectionTargetKind.Inhabitant
            ? _session.ActiveInspection.EntityId
            : _followPawnId;
        if (pawnId < 0) return;

        Inhabitant2D? pawn = world.FindInhabitantById(pawnId);
        if (pawn is null || !pawn.IsLiving || pawn.ActivePath.Count == 0 || pawn.PathCursor >= pawn.ActivePath.Count)
        {
            return;
        }

        _waypointPathScratch.Reset();
        _waypointPathScratch.MoveTo(originX + (pawn.X * tilePx), originY + (pawn.Y * tilePx));
        float lastX = originX + (pawn.X * tilePx);
        float lastY = originY + (pawn.Y * tilePx);

        for (int i = pawn.PathCursor; i < pawn.ActivePath.Count; i++)
        {
            GridTile wp = pawn.ActivePath[i];
            lastX = originX + ((wp.X + 0.5f) * tilePx);
            lastY = originY + ((wp.Y + 0.5f) * tilePx);
            _waypointPathScratch.LineTo(lastX, lastY);
        }

        // High-contrast dark casing stroke + bright gold dashed path + ringed destination pin
        canvas.DrawPath(_waypointPathScratch, _pathOutlinePaint);
        canvas.DrawPath(_waypointPathScratch, _pathLinePaint);
        float pinR = Math.Max(5.5f, tilePx * 0.10f);
        _fillPaint.Color = Color.Argb(220, 24, 28, 22);
        canvas.DrawCircle(lastX, lastY, pinR + 2.2f, _fillPaint);
        _fillPaint.Color = _selectionGold;
        canvas.DrawCircle(lastX, lastY, pinR, _fillPaint);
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
            bool isMovingOrWorking = p.Activity is not (InhabitantActivity.Idle or InhabitantActivity.Resting or InhabitantActivity.Socializing);
            int animFrame = !isMovingOrWorking ? 0 : (((int)((tick / 7L) + p.PawnId) % 2) + 1);

            float size = tilePx * 0.94f;
            float half = size * 0.5f;
            _dstRect.Set(cx - half, cy - (size * 0.66f), cx + half, cy + (size * 0.34f));

            if (p.IsBleedingCritically)
            {
                _strokePaint.Color = Color.Argb((int)(150 + (100 * pulse)), 222, 62, 58);
                _strokePaint.StrokeWidth = 3.2f;
                canvas.DrawCircle(cx, cy - (size * 0.10f), size * 0.44f, _strokePaint);
            }
            else if (p.TicksWithoutFood >= SimulationCatalog.StarvationDamageGraceTicks)
            {
                _strokePaint.Color = Color.Argb((int)(145 + (80 * pulse)), 234, 168, 62);
                _strokePaint.StrokeWidth = 2.8f;
                canvas.DrawCircle(cx, cy - (size * 0.10f), size * 0.42f, _strokePaint);
            }

            Bitmap sprite = _atlas.GetVillagerSprite(p.RoleColorIndex, facingLeft, animFrame);
            canvas.DrawBitmap(sprite, _srcRect, _dstRect, _bitmapPaint);

            float dirSign = facingLeft ? -1.0f : 1.0f;
            if (p.CarriedCargo != CargoKind.None && p.CarriedAmount > 0)
            {
                float hx = cx + (dirSign * size * 0.24f);
                float hy = cy - (size * 0.14f);
                if (p.CarriedCargo == CargoKind.Wood)
                {
                    _fillPaint.Color = Color.Rgb(142, 92, 52);
                    _barRectScratch.Set(hx - (size * 0.14f), hy - (size * 0.08f), hx + (size * 0.14f), hy + (size * 0.08f));
                    canvas.DrawRoundRect(_barRectScratch, 2f, 2f, _fillPaint);
                }
                else if (p.CarriedCargo == CargoKind.Stone)
                {
                    _fillPaint.Color = Color.Rgb(186, 192, 188);
                    _barRectScratch.Set(hx - (size * 0.11f), hy - (size * 0.10f), hx + (size * 0.11f), hy + (size * 0.08f));
                    canvas.DrawRoundRect(_barRectScratch, 2f, 2f, _fillPaint);
                }
                else
                {
                    _fillPaint.Color = Color.Rgb(226, 182, 86);
                    canvas.DrawCircle(hx, hy, size * 0.10f, _fillPaint);
                }
            }
            else
            {
                DrawWorkToolOrStatusEffect(canvas, p, cx, cy, size, dirSign, animFrame, pulse);
            }

            // Show readable name tag ONLY when selected, followed, or closely zoomed in (keeps overview clean!)
            bool isSelected = _session.ActiveInspection.Kind == InspectionTargetKind.Inhabitant &&
                              _session.ActiveInspection.EntityId == p.PawnId;
            bool isFollowed = _followPawnId == p.PawnId;
            if (isSelected || isFollowed || (_zoom >= 1.55f && pawns.Count <= 15))
            {
                _labelPaint.TextSize = Math.Clamp(tilePx * 0.24f, 13f, 20f);
                string name = p.GetLocalizedName(_session.Localization.CurrentLanguageCode);
                float padX = (_labelPaint.MeasureText(name) * 0.5f) + 9f;
                float ly = cy + (size * 0.48f);
                _fillPaint.Color = isSelected || isFollowed ? Color.Argb(215, 24, 32, 24) : Color.Argb(150, 24, 30, 24);
                _barRectScratch.Set(cx - padX, ly - _labelPaint.TextSize - 2f, cx + padX, ly + 6f);
                canvas.DrawRoundRect(_barRectScratch, 6f, 6f, _fillPaint);
                canvas.DrawText(name, cx, ly, _labelPaint);
            }
        }
    }

    private void DrawWorkToolOrStatusEffect(Canvas canvas, Inhabitant2D p, float cx, float cy, float size, float dirSign, int animFrame, float pulse)
    {
        float swing = animFrame == 1 ? -0.14f : 0.12f;
        float tx = cx + (dirSign * size * 0.28f);
        float ty = cy - (size * (0.18f + swing));

        if (p.Activity is InhabitantActivity.ChoppingWood or InhabitantActivity.MiningStone or InhabitantActivity.Building)
        {
            // Draw crisp angled axe/pickaxe/mallet ONLY when actively working (not a lollipop while walking!)
            if (p.TaskProgress <= 0.01f) return;
            _strokePaint.Color = Color.Rgb(126, 86, 52);
            _strokePaint.StrokeWidth = Math.Max(2.2f, size * 0.045f);
            canvas.DrawLine(cx + (dirSign * size * 0.10f), cy - (size * 0.12f), tx, ty, _strokePaint);
            if (p.Activity == InhabitantActivity.Building)
            {
                _fillPaint.Color = Color.Rgb(186, 138, 78);
                _barRectScratch.Set(tx - (size * 0.08f), ty - (size * 0.05f), tx + (size * 0.08f), ty + (size * 0.05f));
                canvas.DrawRoundRect(_barRectScratch, 2f, 2f, _fillPaint);
            }
            else if (p.Activity == InhabitantActivity.MiningStone)
            {
                _strokePaint.Color = Color.Rgb(206, 212, 218);
                _strokePaint.StrokeWidth = Math.Max(2.8f, size * 0.055f);
                canvas.DrawLine(tx - (size * 0.08f), ty - (size * 0.06f), tx + (size * 0.08f), ty + (size * 0.06f), _strokePaint);
            }
            else
            {
                // Sharp axe blade wedge
                _fillPaint.Color = Color.Rgb(210, 216, 222);
                _barRectScratch.Set(tx - (size * 0.04f), ty - (size * 0.07f), tx + (dirSign * size * 0.10f), ty + (size * 0.05f));
                if (_barRectScratch.Left > _barRectScratch.Right)
                {
                    (_barRectScratch.Left, _barRectScratch.Right) = (_barRectScratch.Right, _barRectScratch.Left);
                }
                canvas.DrawRoundRect(_barRectScratch, 2f, 2f, _fillPaint);
            }
        }
        else if (p.Activity is InhabitantActivity.Cooking or InhabitantActivity.Eating)
        {
            _fillPaint.Color = Color.Argb(185, 248, 212, 134);
            canvas.DrawCircle(tx, ty - (size * 0.08f * pulse), size * 0.065f, _fillPaint);
        }
        else if (p.Activity is InhabitantActivity.HarvestingCrop or InhabitantActivity.SowingCrop or InhabitantActivity.Farming)
        {
            _strokePaint.Color = Color.Rgb(138, 178, 86);
            _strokePaint.StrokeWidth = Math.Max(2.0f, size * 0.04f);
            canvas.DrawLine(cx + (dirSign * size * 0.12f), cy - (size * 0.06f), tx, ty + (size * 0.10f), _strokePaint);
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
        else if (p.Activity == InhabitantActivity.Socializing)
        {
            // Soft warm speech bubble above head when genuinely socializing
            _fillPaint.Color = Color.Argb(215, 246, 236, 198);
            _barRectScratch.Set(cx - (size * 0.16f), cy - (size * 0.84f), cx + (size * 0.16f), cy - (size * 0.62f));
            canvas.DrawRoundRect(_barRectScratch, 5f, 5f, _fillPaint);
            _fillPaint.Color = Color.Rgb(86, 114, 82);
            canvas.DrawCircle(cx - (size * 0.05f), cy - (size * 0.73f), 2.2f, _fillPaint);
            canvas.DrawCircle(cx + (size * 0.05f), cy - (size * 0.73f), 2.2f, _fillPaint);
        }
        else if (p.Activity == InhabitantActivity.Resting)
        {
            _cuePaint.TextSize = Math.Clamp(size * 0.22f, 11f, 15f);
            _cuePaint.Color = Color.Argb((int)(140 + (80 * pulse)), 214, 224, 244);
            canvas.DrawText("zZ", cx + (size * 0.22f), cy - (size * (0.58f + (0.06f * pulse))), _cuePaint);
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

            _strokePaint.Color = Color.Argb((int)(120 + (85 * pulse)), 214, 62, 58);
            _strokePaint.StrokeWidth = 2.6f;
            canvas.DrawCircle(cx, cy - (size * 0.08f), size * 0.44f, _strokePaint);

            bool facingLeft = r.TargetX < r.X;
            int frame = (int)((world.GameTick / 8L) + r.Id) & 1;
            _dstRect.Set(cx - half, cy - (size * 0.66f), cx + half, cy + (size * 0.34f));
            canvas.DrawBitmap(_atlas.GetRaiderSprite(facingLeft, frame), _srcRect, _dstRect, _bitmapPaint);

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
        int tintAlpha = Math.Clamp((int)(twilight * 115f), 0, 48);
        _fillPaint.Color = Color.Argb(tintAlpha, 22, 32, 54);
        canvas.DrawRect(0f, 0f, viewW, viewH, _fillPaint);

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

    private void DrawInspectionHalo(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx, float pulse)
    {
        SettlementInspectionTarget target = _session.ActiveInspection;
        if (target.Kind == InspectionTargetKind.None) return;

        float cx = target.WorldX;
        float cy = target.WorldY;
        if (target.Kind == InspectionTargetKind.Inhabitant)
        {
            Inhabitant2D? pawn = world.FindInhabitantById(target.EntityId);
            if (pawn is null || !pawn.IsLiving) return;
            cx = pawn.X;
            cy = pawn.Y;
        }
        else if (target.Kind == InspectionTargetKind.Raider)
        {
            Raider2D? raider = world.FindRaiderById(target.EntityId);
            if (raider is null) return;
            cx = raider.X;
            cy = raider.Y;
        }

        float sx = originX + (cx * tilePx);
        float sy = originY + (cy * tilePx);

        _strokePaint.Color = _selectionGold;
        _strokePaint.StrokeWidth = 3.5f;
        canvas.DrawCircle(sx, sy, tilePx * (0.52f + (0.06f * pulse)), _strokePaint);
    }

    private void DrawFloatingCues(Canvas canvas, ColonySettlement2D world, float originX, float originY, float tilePx)
    {
        ReadOnlySpan<FloatingCue2D> cues = world.FloatingCues;
        _cuePaint.TextSize = Math.Clamp(tilePx * 0.25f, 14f, 20f);
        for (int i = 0; i < cues.Length; i++)
        {
            ref readonly FloatingCue2D cue = ref cues[i];
            if (!cue.Active || string.IsNullOrEmpty(cue.LabelKey)) continue;

            float sx = originX + (cue.WorldX * tilePx);
            float sy = originY + (cue.WorldY * tilePx) - (tilePx * 0.35f);
            // Hold full crisp opacity for first 70% of lifetime, fade smoothly only in final 12 ticks
            int alpha = cue.RemainingTicks >= 12 ? 245 : Math.Clamp(cue.RemainingTicks * 20, 0, 245);
            string text = cue.NumericAmount > 1
                ? $"{_session.Localization.T(cue.LabelKey)} ({cue.NumericAmount})"
                : _session.Localization.T(cue.LabelKey);

            float textW = _cuePaint.MeasureText(text);
            _fillPaint.Color = Color.Argb((int)(alpha * 0.86f), 18, 22, 18);
            _barRectScratch.Set(sx - (textW * 0.5f) - 8f, sy - _cuePaint.TextSize - 2f, sx + (textW * 0.5f) + 8f, sy + 6f);
            canvas.DrawRoundRect(_barRectScratch, 7f, 7f, _fillPaint);

            int rgb = unchecked((int)(cue.ColorArgb & 0x00FFFFFFU));
            int cr = Math.Min(255, ((rgb >> 16) & 0xFF) + 32);
            int cg = Math.Min(255, ((rgb >> 8) & 0xFF) + 32);
            int cb = Math.Min(255, (rgb & 0xFF) + 32);
            _cuePaint.Color = Color.Argb(alpha, cr, cg, cb);
            canvas.DrawText(text, sx, sy, _cuePaint);
        }
    }

    private void ScreenToWorldTile(float screenX, float screenY, out float tileX, out float tileY)
    {
        float tilePx = BaseTileSizePx * _zoom;
        float visibleW = Math.Max(120f, Width - _insetRightPx);
        float visibleH = Math.Max(120f, Height - _insetTopPx - _insetBottomPx);
        float originX = (visibleW * 0.5f) - (_cameraCenterTileX * tilePx);
        float originY = _insetTopPx + (visibleH * 0.5f) - (_cameraCenterTileY * tilePx);
        tileX = (screenX - originX) / tilePx;
        tileY = (screenY - originY) / tilePx;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _atlas.Dispose();
            _scaleDetector.Dispose();
            _bitmapPaint.Dispose();
            _fillPaint.Dispose();
            _strokePaint.Dispose();
            _pathLinePaint.Dispose();
            _pathOutlinePaint.Dispose();
            _pathDashEffect.Dispose();
            _labelPaint.Dispose();
            _cuePaint.Dispose();
            _waypointPathScratch.Dispose();
        }

        base.Dispose(disposing);
    }
}
