using System.Drawing.Drawing2D;
using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private Camera DragViewportCamera(MouseButtons button, Point delta, Size size) => button switch
    {
        MouseButtons.Middle => camera.Pan(delta, size, ViewportTranslationSpeed),
        MouseButtons.Right => camera.Zoom(-delta.Y * 4, new(size.Width / 2, size.Height / 2), size, ViewportTranslationSpeed),
        _ => camera.Orbit(delta, viewportNavigationSpeed)
    };

    private LiveUnrealPreviewOverlay CreateLiveUnrealPreviewOverlay(Action? returnToEdit, Action cameraChanged)
    {
        var overlay = new LiveUnrealPreviewOverlay(LogicalToDeviceUnits(39), returnToEdit, () => viewport.Capture = false);
        var picture = overlay.Picture;
        picture.SizeChanged += (_, _) => RefreshLiveUnrealTools();
        MouseButtons navigation = MouseButtons.None;
        Point lastPosition = default;
        bool overImage = false;
        picture.MouseDown += (_, e) =>
        {
            if (LiveUnrealSwitchingCharacter)
                return;
            if (overlay.DirectInput)
            {
                if (ToViewport(e) is { } mapped)
                    viewport.SendMouseDown(mapped);
                return;
            }
            if (!CanFrameViewport || navigation != MouseButtons.None ||
                e.Button is not (MouseButtons.Left or MouseButtons.Middle or MouseButtons.Right) ||
                !overlay.ImageBounds.Contains(e.Location))
                return;

            picture.Focus();
            picture.Capture = true;
            navigation = e.Button;
            lastPosition = e.Location;
            picture.Cursor = navigation switch
            {
                MouseButtons.Left => Cursors.Hand,
                MouseButtons.Middle => Cursors.SizeAll,
                _ => Cursors.SizeNS
            };
        };
        picture.MouseMove += (_, e) =>
        {
            if (LiveUnrealSwitchingCharacter)
                return;
            if (overlay.DirectInput)
            {
                if (ToViewport(e, allowCapture: true) is { } mapped)
                {
                    overImage = true;
                    viewport.SendMouseMove(mapped);
                    picture.Cursor = viewport.Cursor;
                }
                else
                    ClearHover();
                return;
            }
            if (navigation == MouseButtons.None || !picture.Capture || !CanFrameViewport)
                return;

            var delta = new Point(e.X - lastPosition.X, e.Y - lastPosition.Y);
            lastPosition = e.Location;
            SetCamera(DragViewportCamera(navigation, delta, overlay.ImageBounds.Size));
        };
        picture.MouseUp += (_, e) =>
        {
            if (overlay.DirectInput)
            {
                if (ToViewport(e, allowCapture: true) is { } mapped)
                    viewport.SendMouseUp(mapped);
                return;
            }
            if (e.Button == navigation)
                picture.Capture = false;
        };
        picture.MouseCaptureChanged += (_, _) =>
        {
            if (picture.Capture)
                return;

            navigation = MouseButtons.None;
            picture.Cursor = Cursors.Default;
        };
        picture.MouseWheel += (_, e) =>
        {
            if (LiveUnrealSwitchingCharacter)
                return;
            if (overlay.DirectInput)
            {
                if (ToViewport(e) is { } mapped)
                    viewport.SendMouseWheel(mapped);
                return;
            }
            var bounds = overlay.ImageBounds;
            if (!CanFrameViewport || !bounds.Contains(e.Location))
                return;

            var cursor = new Point(e.X - bounds.X, e.Y - bounds.Y);
            SetCamera(camera.Zoom(e.Delta, cursor, bounds.Size, ViewportTranslationSpeed));
        };
        picture.MouseLeave += (_, _) => ClearHover();
        return overlay;

        MouseEventArgs? ToViewport(MouseEventArgs e, bool allowCapture = false)
        {
            var bounds = overlay.ImageBounds;
            if (!(allowCapture && viewport.Capture) &&
                (!bounds.Contains(e.Location) || !LiveUnrealToolsMatchCamera()))
                return null;
            return new MouseEventArgs(e.Button, e.Clicks, e.X - bounds.X, e.Y - bounds.Y, e.Delta);
        }

        void ClearHover()
        {
            if (!overImage || viewport.Capture)
                return;
            overImage = false;
            viewport.SendMouseLeave();
            picture.Cursor = Cursors.Default;
        }

        void SetCamera(Camera next)
        {
            if (next == camera)
                return;

            camera = next;
            UpdateViewportFraming();
            overlay.SetStatus("正在更新视角…");
            cameraChanged();
        }
    }

    private bool LiveUnrealToolsMatchCamera() => !busy && !uploading && !LiveUnrealSwitchingCharacter &&
        LastLiveUnrealFrame?.RequestedCamera == camera;

    private void RefreshLiveUnrealTools()
    {
        if (liveUnrealOverlay is not { DirectInput: true } overlay)
            return;
        viewportLayout.SetLumenInputBounds(overlay.ImageBoundsInView);
        if (!LiveUnrealToolsMatchCamera() || worker is not { } view)
        {
            overlay.SetTools(camera, null, null);
            return;
        }

        var markers = sculptSession is not null ? SculptMaskMarkers(camera, ViewSize) :
            headEditor is { } head && CanManipulateHeadPreview(head) ? HeadEditMarkers(head, view.VisibleScene) :
            fusionEditor is { } fusion ? FusionMarkers(fusion, view.VisibleScene, camera, ViewSize) : null;
        overlay.SetTools(camera, markers, SculptBrushGuides() ?? BodyMeasurementGuides());
    }

    // The real native control still receives capture and normal Win32 drag messages.
    // The image forwards only the mouse events it receives before or outside that capture.
    private sealed class ViewportInputSurface : SculptPointerSurface;

    private sealed class LiveUnrealPreviewOverlay : Panel
    {
        private const string NavigationHint = "左拖环绕 · 中拖平移 · 右拖或滚轮缩放";
        private const string DirectHint = "拖动标记编辑 · 空白处环绕 · 中拖平移 · 滚轮缩放";
        private readonly Action releaseDirectInput;
        private readonly LiveUnrealPicture surface;
        private string status = "正在连接…";
        internal bool DirectInput { get; private set; }
        internal Panel View => this;
        internal PictureBox Picture => surface;
        internal Label Caption { get; }
        internal Size ViewportSize => new(Math.Clamp(Picture.ClientSize.Width, 1, 8192),
            Math.Clamp(Picture.ClientSize.Height, 1, 8192));

        internal Rectangle ImageBounds
        {
            get
            {
                var area = Picture.ClientRectangle;
                if (Picture.Image is not { } image)
                    return area;

                // Match PictureBox Zoom so cursor-anchored zoom uses the visible image.
                float scale = MathF.Min(area.Width / (float)image.Width, area.Height / (float)image.Height);
                int width = (int)(image.Width * scale);
                int height = (int)(image.Height * scale);
                return new((area.Width - width) / 2, (area.Height - height) / 2, width, height);
            }
        }

        internal Rectangle ImageBoundsInView
        {
            get
            {
                var bounds = ImageBounds;
                bounds.Offset(Picture.Location);
                return bounds;
            }
        }

        internal LiveUnrealPreviewOverlay(int headerHeight, Action? returnToEdit, Action releaseDirectInput)
        {
            this.releaseDirectInput = releaseDirectInput;
            Name = "viewportLiveUnrealPreview";
            BackColor = StudioStyle.Surface;

            Caption = StudioStyle.Label("", StudioStyle.Text);
            Caption.Name = "viewportLiveUnrealCaption";
            Caption.Dock = DockStyle.Fill;
            Caption.TextAlign = ContentAlignment.MiddleLeft;
            Caption.AutoSize = false;
            Caption.AutoEllipsis = true;
            SetStatus("正在连接…");

            var header = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = headerHeight,
                ColumnCount = returnToEdit is null ? 1 : 2,
                RowCount = 1,
                BackColor = StudioStyle.Raised,
                Padding = new Padding(8, 3, 6, 3)
            };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.Controls.Add(Caption, 0, 0);
            if (returnToEdit is not null)
            {
                var back = StudioStyle.Button("返回编辑");
                back.Name = "viewportLiveUnrealReturn";
                back.Anchor = AnchorStyles.Right;
                back.Margin = Padding.Empty;
                back.Click += (_, _) => returnToEdit();
                header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                header.Controls.Add(back, 1, 0);
            }

            surface = new LiveUnrealPicture(this)
            {
                Name = "viewportLiveUnrealImage",
                Dock = DockStyle.Fill,
                AccessibleName = "UE 实时预览画面",
                AccessibleDescription = NavigationHint,
                SizeMode = PictureBoxSizeMode.Zoom
            };
            Controls.Add(Picture);
            Controls.Add(header);
        }

        internal void SetStatus(string state)
        {
            status = state;
            string hint = DirectInput ? DirectHint : NavigationHint;
            Caption.Text = string.IsNullOrEmpty(state) ? $"UE 实时预览 · {hint}" : $"UE 实时预览 · {state} · {hint}";
        }

        internal void SetDirectInput(bool enabled)
        {
            if (DirectInput == enabled)
                return;
            DirectInput = enabled;
            Picture.Capture = false;
            if (!enabled)
            {
                releaseDirectInput();
                SetTools(default, null, null);
            }
            Picture.AccessibleDescription = enabled ? DirectHint : NavigationHint;
            SetStatus(status);
        }

        internal void SetTools(Camera camera, ViewportMarker[]? markers, ViewportGuideSegment[]? guides) =>
            surface.SetTools(camera, markers, guides);

        // The overlay owns the frame after the UI thread assigns it.
        internal void SetFrame(Bitmap? image)
        {
            if (ReferenceEquals(Picture.Image, image))
                return;

            var previous = Picture.Image;
            Picture.Image = image;
            previous?.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SetDirectInput(false);
                var image = Picture.Image;
                Picture.Image = null;
                image?.Dispose();
            }
            base.Dispose(disposing);
        }

        private sealed class LiveUnrealPicture : PictureBox
        {
            private static readonly Color Highlight = Color.FromArgb(224, 224, 224);
            private static readonly Color Neutral = Color.FromArgb(150, 150, 150);
            private static readonly Color[] Axes = [Color.FromArgb(242, 77, 66), Color.FromArgb(107, 207, 92),
                Color.FromArgb(94, 156, 255)];
            private static readonly Color[] Crosses = [Color.FromArgb(255, 199, 38), Color.FromArgb(61, 219, 255),
                Color.FromArgb(89, 255, 117), Color.White];
            private readonly LiveUnrealPreviewOverlay overlay;
            private Camera toolCamera;
            private ViewportMarker[]? markers;
            private ViewportGuideSegment[]? guides;

            internal LiveUnrealPicture(LiveUnrealPreviewOverlay overlay)
            {
                this.overlay = overlay;
                SetStyle(ControlStyles.Selectable | ControlStyles.OptimizedDoubleBuffer, true);
                TabStop = true;
            }

            internal void SetTools(Camera camera, ViewportMarker[]? points, ViewportGuideSegment[]? lines)
            {
                if ((toolCamera == camera || lines is not { Length: > 0 }) && markers.AsSpan().SequenceEqual(points) &&
                    guides.AsSpan().SequenceEqual(lines))
                    return;
                toolCamera = camera;
                markers = points;
                guides = lines;
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                var bounds = overlay.ImageBounds;
                if (bounds.Width == 0 || bounds.Height == 0 ||
                    markers is not { Length: > 0 } && guides is not { Length: > 0 })
                    return;

                var graphics = e.Graphics;
                var state = graphics.Save();
                graphics.SetClip(bounds, CombineMode.Intersect);
                graphics.TranslateTransform(bounds.X, bounds.Y);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                if (guides is { Length: > 0 })
                    PaintGuides(graphics, bounds.Size, guides);
                if (markers is { Length: > 0 })
                    PaintMarkers(graphics, markers);
                graphics.Restore(state);
            }

            private void PaintGuides(Graphics graphics, Size size, ViewportGuideSegment[] segments)
            {
                using var pen = new Pen(Color.FromArgb(51, 232, 245));
                var matrix = toolCamera.Matrix(size);
                foreach (var segment in segments)
                    if (Project(segment.First) is { } first && Project(segment.Last) is { } last)
                        graphics.DrawLine(pen, first, last);

                PointF? Project(Vector3 position)
                {
                    var clip = Vector4.Transform(new Vector4(position, 1), matrix);
                    if (!(clip.W > 0 && clip.Z >= 0 && clip.Z <= clip.W))
                        return null;
                    float x = (clip.X / clip.W + 1) * size.Width * .5f;
                    float y = (1 - clip.Y / clip.W) * size.Height * .5f;
                    return float.IsFinite(x) && float.IsFinite(y) ? new PointF(Math.Clamp(x, -32768, 32768),
                        Math.Clamp(y, -32768, 32768)) : null;
                }
            }

            private static void PaintMarkers(Graphics graphics, ViewportMarker[] points)
            {
                using var pen = new Pen(Highlight);
                using var brush = new SolidBrush(Highlight);
                var axes = new Point?[3];
                Point? sculptNormal = null;
                foreach (var marker in points)
                {
                    var point = new Point(marker.X, marker.Y);
                    int style = marker.Style;
                    switch (style)
                    {
                        case 3300:
                            sculptNormal = point;
                            break;
                        case 3310:
                            if (sculptNormal is { } origin)
                                Line(origin, point, Axes[0], 2);
                            sculptNormal = null;
                            break;
                        case >= 3100 and <= 3102:
                            axes[style - 3100] = point;
                            break;
                        case >= 3110 and <= 3112:
                            int axis = style - 3110;
                            if (axes[axis] is { } previous)
                                Line(previous, point, Axes[axis], 2);
                            axes[axis] = point;
                            break;
                        case >= 3200 and <= 3202:
                            Circle(point, 5, Axes[style - 3200], 0);
                            break;
                        case >= 3403 and <= 3424 or >= 3503 and <= 3524:
                            int extent = style % 100;
                            brush.Color = style >= 3500 ? Color.White : Highlight;
                            graphics.FillRectangle(brush, point.X - extent, point.Y - extent, 2 * extent + 1, 2 * extent + 1);
                            break;
                        case > 1000 and <= 1512:
                            Circle(point, style - 1000, Highlight, 1);
                            break;
                        case >= 306 and <= 349:
                            int radius = (style - 300) / 2;
                            Color ink = style % 2 == 1 ? Highlight : Neutral;
                            Circle(point, radius, ink, Math.Max(1, radius / 4));
                            Circle(point, Math.Max(1, radius / 6), ink, 0);
                            break;
                        case >= 2003 and <= 2624:
                            int markRadius = style % 100;
                            if (markRadius is >= 3 and <= 24)
                            {
                                int type = style / 100;
                                Color color = type switch
                                {
                                    20 or 25 => Highlight,
                                    22 => Color.FromArgb(110, 110, 110),
                                    24 => Axes[0],
                                    26 => Color.FromArgb(176, 117, 237),
                                    _ => Neutral
                                };
                                int thickness = type switch
                                {
                                    20 or 23 or 26 => 0,
                                    21 or 22 => Math.Max(1, markRadius / 6),
                                    _ => 1
                                };
                                Circle(point, markRadius, color, thickness);
                            }
                            break;
                        case >= 0 and <= 3:
                            Cross(point, 7, Color.FromArgb(13, 15, 20), 4);
                            Cross(point, 6, Crosses[style], 2);
                            break;
                    }
                }

                void Circle(Point point, int radius, Color color, int thickness)
                {
                    var box = new Rectangle(point.X - radius, point.Y - radius, 2 * radius, 2 * radius);
                    if (thickness == 0)
                    {
                        brush.Color = color;
                        graphics.FillEllipse(brush, box);
                    }
                    else
                    {
                        pen.Color = color;
                        pen.Width = thickness;
                        graphics.DrawEllipse(pen, box);
                    }
                }

                void Cross(Point point, int extent, Color color, int width)
                {
                    Line(new Point(point.X - extent, point.Y), new Point(point.X + extent, point.Y), color, width);
                    Line(new Point(point.X, point.Y - extent), new Point(point.X, point.Y + extent), color, width);
                }

                void Line(Point from, Point to, Color color, int width)
                {
                    pen.Color = color;
                    pen.Width = width;
                    graphics.DrawLine(pen, from, to);
                }
            }
        }
    }
}
