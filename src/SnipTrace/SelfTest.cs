using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PixelFormats = System.Windows.Media.PixelFormats;
using SnipTrace.App.Infrastructure.Capture;
using SnipTrace.App.Infrastructure.Encoding;
using SnipTrace.App.Infrastructure.Platform;
using SnipTrace.App.Presentation.Editing;
using SnipTrace.App.Presentation.Recording;
using SnipTrace.App.Presentation.Selection;
using SnipTrace.App.Presentation.Views;
using SnipTrace.Domain;
using Color = System.Drawing.Color;

namespace SnipTrace.App;

/// <summary>
/// 编码管线自检（--selftest）：验证 GIF 可解码、帧去重、循环标记与 MP4 编码可用性。
/// 结果与临时文件写入 exe 旁的 selftest 目录；渲染截图默认写入仓库 docs\images（不入库）。
/// </summary>
internal static class SelfTest
{
    /// <summary>自检截图的输出目录：仓库内运行时为 docs\images，否则退回 exe 旁的 selftest。</summary>
    private static readonly string ShotRoot = ResolveShotRoot();

    public static int Run()
    {
        int failures = 0;
        string root = Path.Combine(AppContext.BaseDirectory, "selftest");
        Directory.CreateDirectory(root);
        string logPath = Path.Combine(root, "result.txt");
        using var writer = new StreamWriter(logPath, false) { AutoFlush = true };

        void Check(string name, bool ok, string? detail = null)
        {
            if (!ok) failures++;
            string line = $"{(ok ? "PASS" : "FAIL")}  {name}{(string.IsNullOrEmpty(detail) ? string.Empty : " -> " + detail)}";
            writer.WriteLine(line);
            Console.WriteLine(line);
        }

        try
        {
            const int width = 64;
            const int height = 40;
            string gifPath = Path.Combine(root, "roundtrip.gif");
            using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.Clear(Color.Red);
                    using var blue = new SolidBrush(Color.Blue);
                    graphics.FillRectangle(blue, width / 2, 0, width / 2, height);
                }

                using var stream = new FileStream(gifPath, FileMode.Create, FileAccess.Write);
                using var encoder = new GifStreamEncoder(stream, width, height);
                encoder.AddFrame(bitmap, 100);
                encoder.AddFrame(bitmap, 100);
            }

            using (var decoded = new Bitmap(gifPath))
            {
                Check("GIF 尺寸保持", decoded.Width == width && decoded.Height == height, $"{decoded.Width}×{decoded.Height}");
                var left = decoded.GetPixel(10, 10);
                var right = decoded.GetPixel(50, 10);
                Check("GIF 颜色正确", Near(left, Color.Red) && Near(right, Color.Blue), $"{left} / {right}");
                int frames = decoded.GetFrameCount(FrameDimension.Time);
                Check("GIF 连续重复帧合并", frames == 1, frames.ToString());
            }

            Check("GIF 循环标记", ContainsLoopBlock(gifPath));

            // 大画布 + 多颜色：覆盖 LZW 码长 9→12 位的增长与码表重置路径。
            // 码长时序错位时像素流会被截断，表现为只有顶部一条内容、其余发黑。
            const int bigWidth = 900;
            const int bigHeight = 350;
            string bigGifPath = Path.Combine(root, "large.gif");
            using (var source = new Bitmap(bigWidth, bigHeight, PixelFormat.Format32bppArgb))
            {
                using (var graphics = Graphics.FromImage(source))
                {
                    for (int y = 0; y < bigHeight; y += 10)
                    {
                        using var brush = new SolidBrush(Color.FromArgb(255, (y * 7) % 256, (y * 3) % 256, (y * 11) % 256));
                        graphics.FillRectangle(brush, 0, y, bigWidth, 10);
                    }
                }

                using (var stream = new FileStream(bigGifPath, FileMode.Create, FileAccess.Write))
                {
                    using var encoder = new GifStreamEncoder(stream, bigWidth, bigHeight);
                    encoder.AddFrame(source, 100);
                }

                using var decoded = new Bitmap(bigGifPath);
                var expected = source.GetPixel(10, bigHeight - 5);
                var actual = decoded.GetPixel(10, bigHeight - 5);
                Check("GIF 大画布像素流完整", Near(actual, expected), $"{actual} / 期望 {expected}");
            }

            var (mp4Available, reason) = Mp4Encoder.ProbeAvailability(root);
            Check("MP4 编码器可用", mp4Available, reason);

            if (mp4Available)
            {
                string mp4Path = Path.Combine(root, "roundtrip.mp4");
                using (var bitmap = new Bitmap(320, 240, PixelFormat.Format32bppArgb))
                {
                    using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.DarkSlateBlue);
                    using var encoder = new Mp4Encoder(mp4Path, 320, 240, 30, 2_000_000);
                    for (int i = 0; i < 10; i++) encoder.WriteFrame(bitmap, i * 333_333L);
                    encoder.Finish();
                }

                var info = new FileInfo(mp4Path);
                Check("MP4 文件生成", info.Exists && info.Length > 1000, info.Exists ? info.Length + " 字节" : "缺失");
            }

            var document = new AnnotationDocument(width, height);
            document.Add(new NumberBadgeAnnotation { Number = 1, Center = new PointD(20, 20), FontSize = 16 });
            using (var source = new Bitmap(gifPath))
            {
                var rendered = AnnotationRenderer.Render(ImageUtil.ToBitmapSource(source), document);
                Check("导出严格 1:1 像素", rendered.PixelWidth == width && rendered.PixelHeight == height,
                    $"{rendered.PixelWidth}×{rendered.PixelHeight}");
            }

            // 序号标记形状冒烟：所有形状 × 填充/边框 渲染成 PNG 供人工验收。
            try
            {
                var shapes = new[]
                {
                    (BadgeShape.Circle, "圆"), (BadgeShape.Triangle, "三角"), (BadgeShape.Square, "方"),
                    (BadgeShape.Pentagon, "五边"), (BadgeShape.Hexagon, "六边"), (BadgeShape.Heart, "心")
                };
                var badgeDoc = new AnnotationDocument(560, 330);
                for (int i = 0; i < shapes.Length; i++)
                {
                    badgeDoc.Add(new NumberBadgeAnnotation
                    {
                        Number = i + 1,
                        Center = new PointD(50 + i * 88, 78),
                        FontSize = 22,
                        Shape = shapes[i].Item1,
                        FillMode = BadgeFillMode.Fill
                    });
                    badgeDoc.Add(new NumberBadgeAnnotation
                    {
                        Number = i + 1,
                        Center = new PointD(50 + i * 88, 165),
                        FontSize = 22,
                        Shape = shapes[i].Item1,
                        FillMode = BadgeFillMode.Outline,
                        Style = new AnnotationStyle(0xFF4C8DFF, 3, 1)
                    });
                }

                // 箭头端头 / 多段 / 直角折线：与编辑器工具条选项一一对应。
                var arrowStyle = new AnnotationStyle(0xFFFF6B5F, 3, 1);
                badgeDoc.Add(new ShapeAnnotation(AnnotationKind.Arrow,
                    new[] { new PointD(40, 225), new PointD(150, 225) }, arrowStyle) { ArrowHead = ArrowHead.End });
                badgeDoc.Add(new ShapeAnnotation(AnnotationKind.Arrow,
                    new[] { new PointD(200, 225), new PointD(310, 225) }, arrowStyle) { ArrowHead = ArrowHead.Both });
                badgeDoc.Add(new ShapeAnnotation(AnnotationKind.Arrow,
                    new[] { new PointD(360, 225), new PointD(470, 225) }, arrowStyle) { ArrowHead = ArrowHead.None });
                badgeDoc.Add(new ShapeAnnotation(AnnotationKind.Arrow,
                    new[] { new PointD(60, 265), new PointD(170, 265), new PointD(170, 300), new PointD(300, 300) }, arrowStyle)
                {
                    ArrowHead = ArrowHead.End,
                    Elbow = true
                });
                badgeDoc.Add(new ShapeAnnotation(AnnotationKind.Arrow,
                    new[] { new PointD(360, 265), new PointD(420, 300), new PointD(470, 265), new PointD(520, 300) }, arrowStyle)
                {
                    ArrowHead = ArrowHead.End
                });

                using (var canvas = new Bitmap(560, 330, PixelFormat.Format32bppArgb))
                {
                    using (var graphics = Graphics.FromImage(canvas)) graphics.Clear(Color.FromArgb(24, 32, 44));
                    var badgeImage = AnnotationRenderer.Render(ImageUtil.ToBitmapSource(canvas), badgeDoc);
                    string badgePath = Path.Combine(ShotRoot, "badge-shapes.png");
                    ImageUtil.SavePng(badgeImage, badgePath);
                    Check("序号与箭头形状渲染", File.Exists(badgePath) && new FileInfo(badgePath).Length > 1000, badgePath);
                }
            }
            catch (Exception badgeEx)
            {
                Check("序号与箭头形状渲染", false, badgeEx.Message);
            }
        }
        catch (Exception ex)
        {
            Check("自检未抛出异常", false, ex.Message + " @ " + ex.StackTrace?.Split('\n')[0]);
        }

        CheckWindowLayouts(root, Check);
        CheckWindowFrame(Check);
        CheckThemeSwitch(Check);
        CheckSettingsLiveApply(Check);
        CheckAboutPage(ShotRoot, Check);
        CheckUpdateService(Check);
        CheckTrayOptions(Check);
        CheckTrayLocalization(Check);
        CheckAllLanguages(Check);
        CheckLanguageParity(Check);
        CheckFormatStrings(Check);
        CheckFfmpegOptimizers(Check);
        CheckFfmpegPipeline(root, Check);
        CheckEditorInteractions(Check);
        CheckEditorPanelSync(Check);
        CheckEditorUndoRedo(Check);
        CheckHighlightRender(Check);
        CheckMosaicBrush(ShotRoot, Check);
        CheckEditorStyleBar(Check);
        CheckArrowHeadRender(Check);
        CheckSelectionMaskRender(Check);
        CheckSelectionToolbar(ShotRoot, Check);

        writer.WriteLine($"失败 {failures}");
        return failures;
    }

    /// <summary>
    /// 截图目录解析：优先环境变量 SNIPTRACE_SHOTS_DIR，其次从 exe 目录向上找带 SnipTrace.slnx 与 docs 的仓库根，
    /// 命中则用 docs\images；打包安装后没有仓库结构，退回 exe 旁的 selftest。
    /// </summary>
    private static string ResolveShotRoot()
    {
        string? custom = Environment.GetEnvironmentVariable("SNIPTRACE_SHOTS_DIR");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            string full = Path.GetFullPath(custom);
            Directory.CreateDirectory(full);
            return full;
        }

        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SnipTrace.slnx")) &&
                Directory.Exists(Path.Combine(dir.FullName, "docs")))
            {
                string shots = Path.Combine(dir.FullName, "docs", "images");
                Directory.CreateDirectory(shots);
                return shots;
            }
        }

        string fallback = Path.Combine(AppContext.BaseDirectory, "selftest");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    /// <summary>高亮渲染半透明：同色画笔不透明作对照，保证覆盖层 / 编辑器 / 导出一致。</summary>
    private static void CheckHighlightRender(Action<string, bool, string?> check)
    {
        try
        {
            using var source = new Bitmap(160, 80);
            using (var graphics = Graphics.FromImage(source)) graphics.Clear(Color.White);
            var white = ImageUtil.ToBitmapSource(source);

            var highlight = new AnnotationDocument(160, 80);
            highlight.Add(new ShapeAnnotation(AnnotationKind.Highlight, new[] { new PointD(20, 40), new PointD(140, 40) })
            {
                Style = new AnnotationStyle(0xFFFF6B5F, 14, 1)
            });
            var rendered = AnnotationRenderer.Render(white, highlight);

            var sample = new byte[4];
            rendered.CopyPixels(new Int32Rect(80, 40, 1, 1), sample, 4, 0);
            int highlightGreen = sample[1];

            // 同色画笔（不透明）作对照。
            var pen = new AnnotationDocument(160, 80);
            pen.Add(new ShapeAnnotation(AnnotationKind.Pen, new[] { new PointD(20, 40), new PointD(140, 40) })
            {
                Style = new AnnotationStyle(0xFFFF6B5F, 14, 1)
            });
            var penRendered = AnnotationRenderer.Render(white, pen);
            var penSample = new byte[4];
            penRendered.CopyPixels(new Int32Rect(80, 40, 1, 1), penSample, 4, 0);
            int penGreen = penSample[1];

            // 半透明会被白底提亮（G 明显高于纯色的 107），不透明则保持原色。
            check("高亮半透明渲染", highlightGreen > 150 && highlightGreen < 250, $"G={highlightGreen}");
            check("画笔仍不透明", penGreen < 130, $"G={penGreen}");

            // 存一张对比图：同一段文字上，高亮仍能看见文字，同色画笔则盖住文字。
            using var demo = new Bitmap(320, 120);
            using (var graphics = Graphics.FromImage(demo))
            {
                graphics.Clear(Color.White);
                using var font = new Font("Segoe UI", 13);
                using var textBrush = new SolidBrush(Color.FromArgb(40, 50, 60));
                graphics.DrawString("Highlight: text still visible", font, textBrush, 12, 48);
                graphics.DrawString("Pen: text covered", font, textBrush, 12, 88);
            }

            var demoDocument = new AnnotationDocument(320, 120);
            demoDocument.Add(new ShapeAnnotation(AnnotationKind.Highlight,
                new[] { new PointD(8, 58), new PointD(312, 58) }) { Style = new AnnotationStyle(0xFFFF6B5F, 18, 1) });
            demoDocument.Add(new ShapeAnnotation(AnnotationKind.Pen,
                new[] { new PointD(8, 98), new PointD(312, 98) }) { Style = new AnnotationStyle(0xFFFF6B5F, 6, 1) });

            string path = Path.Combine(ShotRoot, "highlight-transparency.png");
            ImageUtil.SavePng(AnnotationRenderer.Render(ImageUtil.ToBitmapSource(demo), demoDocument), path);
            check("高亮对比图输出", File.Exists(path) && new FileInfo(path).Length > 500, "已生成对比图");
        }
        catch (Exception ex)
        {
            check("高亮半透明渲染", false, ex.Message);
        }
    }

    /// <summary>马赛克笔刷：沿轨迹按块取平均色（块内一致），笔迹之外保持原图。</summary>
    private static void CheckMosaicBrush(string shots, Action<string, bool, string?> check)
    {
        try
        {
            const int width = 200;
            const int height = 100;
            using var source = new Bitmap(width, height);
            using (var graphics = Graphics.FromImage(source))
            {
                graphics.Clear(Color.White);
                using var warm = new SolidBrush(Color.FromArgb(255, 210, 60));
                using var cool = new SolidBrush(Color.FromArgb(40, 110, 255));
                for (int x = 0; x < width; x += 2)
                {
                    graphics.FillRectangle(warm, x, 0, 1, height);
                    graphics.FillRectangle(cool, x + 1, 0, 1, height);
                }
            }

            var image = ImageUtil.ToBitmapSource(source);
            var document = new AnnotationDocument(width, height);
            document.Add(new ShapeAnnotation(AnnotationKind.Mosaic,
                new[] { new PointD(20, 50), new PointD(90, 50), new PointD(180, 50) })
            {
                Style = new AnnotationStyle(0xFFFF6B5F, 8, 1) // 块 16 px
            });

            var rendered = AnnotationRenderer.Render(image, document);

            Color Pixel(int x, int y)
            {
                var bytes = new byte[4];
                rendered.CopyPixels(new Int32Rect(x, y, 1, 1), bytes, 4, 0);
                return Color.FromArgb(bytes[2], bytes[1], bytes[0]);
            }

            // 同一块内取两点：马赛克块内颜色必须一致。
            var inBlockA = Pixel(97, 49);
            var inBlockB = Pixel(110, 62);
            check("马赛克块内颜色一致", inBlockA.ToArgb() == inBlockB.ToArgb(), $"{inBlockA} / {inBlockB}");

            // 笔迹之外仍是原图的 1 px 竖条纹（相邻像素不同）。
            var outsideA = Pixel(150, 90);
            var outsideB = Pixel(151, 90);
            check("马赛克不改造笔迹之外", outsideA.ToArgb() != outsideB.ToArgb(), $"{outsideA} / {outsideB}");

            // 存一张笔刷示意：在彩色渐变 + 文字上沿波浪笔迹打码。
            using var demo = new Bitmap(320, 140);
            using (var graphics = Graphics.FromImage(demo))
            {
                using var gradient = new System.Drawing.Drawing2D.LinearGradientBrush(
                    new Rectangle(0, 0, 320, 140),
                    Color.FromArgb(30, 90, 160), Color.FromArgb(240, 180, 60), 25f);
                graphics.FillRectangle(gradient, 0, 0, 320, 140);
                using var font = new Font("Microsoft YaHei", 13);
                using var textBrush = new SolidBrush(Color.FromArgb(250, 250, 250));
                graphics.DrawString("马赛克笔刷：沿拖动轨迹打码", font, textBrush, 14, 18);
                graphics.DrawString("敏感信息 1234-5678", font, textBrush, 14, 96);
            }

            var demoDocument = new AnnotationDocument(320, 140);
            demoDocument.Add(new ShapeAnnotation(AnnotationKind.Mosaic,
                new[]
                {
                    new PointD(18, 30), new PointD(80, 34), new PointD(140, 24),
                    new PointD(210, 30), new PointD(300, 26)
                })
            {
                Style = new AnnotationStyle(0xFFFF6B5F, 10, 1)
            });
            demoDocument.Add(new ShapeAnnotation(AnnotationKind.Mosaic,
                new[] { new PointD(150, 104), new PointD(232, 104) })
            {
                Style = new AnnotationStyle(0xFFFF6B5F, 12, 1)
            });

            string path = Path.Combine(shots, "mosaic-brush.png");
            ImageUtil.SavePng(AnnotationRenderer.Render(ImageUtil.ToBitmapSource(demo), demoDocument), path);
            check("马赛克笔刷渲染", File.Exists(path) && new FileInfo(path).Length > 500, path);
        }
        catch (Exception ex)
        {
            check("马赛克笔刷渲染", false, ex.Message);
        }
    }

    /// <summary>
    /// 编辑器选中文本 / 图形后浮出样式条：文本给字号芯片、图形给线宽芯片，右侧都有颜色块。
    /// </summary>
    private static void CheckEditorStyleBar(Action<string, bool, string?> check)
    {
        EditorWindow? editor = null;
        try
        {
            using var source = new Bitmap(360, 220);
            using (var graphics = Graphics.FromImage(source)) graphics.Clear(Color.White);
            editor = new EditorWindow(ImageUtil.ToBitmapSource(source), "selftest-stylebar");
            editor.Show();
            editor.UpdateLayout();

            var text = new TextAnnotation
            {
                Origin = new PointD(40, 40),
                Text = "样式条",
                FontSize = 24,
                Style = new AnnotationStyle(0xFFFF6B5F, 3, 1)
            };
            editor.Canvas.Document!.Add(text);
            editor.Canvas.SelectAnnotation(text);
            editor.UpdateLayout();

            bool textVisible = editor.StyleBar.Visibility == Visibility.Visible;
            bool textSizes = editor.StyleBarSizePanel.Children.Count == 3;
            bool textColors = editor.StyleBarColorPanel.Children.Count > 0;
            bool textChecked = editor.StyleBarSizePanel.Children.OfType<ToggleButton>().Any(t => t.IsChecked == true);
            check("选中文本弹出字号 + 颜色条", textVisible && textSizes && textColors && textChecked,
                $"visible={textVisible} sizes={editor.StyleBarSizePanel.Children.Count} colors={editor.StyleBarColorPanel.Children.Count} checked={textChecked}");

            var shape = new ShapeAnnotation(AnnotationKind.Rectangle,
                new[] { new PointD(40, 120), new PointD(140, 180) },
                new AnnotationStyle(0xFF4EA1FF, 3, 1));
            editor.Canvas.Document.Add(shape);
            editor.Canvas.SelectAnnotation(shape);
            editor.UpdateLayout();

            bool shapeVisible = editor.StyleBar.Visibility == Visibility.Visible;
            bool shapeChips = editor.StyleBarSizePanel.Children.Count == 3;
            bool shapeChecked = editor.StyleBarSizePanel.Children.OfType<ToggleButton>().Any(t => t.IsChecked == true);
            check("选中图形弹出线宽 + 颜色条", shapeVisible && shapeChips && shapeChecked && editor.StyleBarColorPanel.Children.Count > 0,
                $"visible={shapeVisible} sizes={editor.StyleBarSizePanel.Children.Count} checked={shapeChecked} colors={editor.StyleBarColorPanel.Children.Count}");
        }
        catch (Exception ex)
        {
            check("选中文本弹出字号 + 颜色条", false, ex.Message);
        }
        finally
        {
            editor?.Close();
        }
    }

    /// <summary>箭头端头随线宽缩放：细线端头窄、粗线端头宽，同一位置取样可区分。</summary>
    private static void CheckArrowHeadRender(Action<string, bool, string?> check)
    {
        try
        {
            using var source = new Bitmap(260, 160);
            using (var graphics = Graphics.FromImage(source)) graphics.Clear(Color.White);
            var white = ImageUtil.ToBitmapSource(source);

            var document = new AnnotationDocument(260, 160);
            document.Add(new ShapeAnnotation(AnnotationKind.Arrow, new[] { new PointD(20, 40), new PointD(220, 40) })
            {
                Style = new AnnotationStyle(0xFF1B2430, 1, 1)
            });
            document.Add(new ShapeAnnotation(AnnotationKind.Arrow, new[] { new PointD(20, 120), new PointD(220, 120) })
            {
                Style = new AnnotationStyle(0xFF1B2430, 16, 1)
            });

            var rendered = AnnotationRenderer.Render(white, document);

            var thin = new byte[4];
            var thick = new byte[4];
            rendered.CopyPixels(new Int32Rect(190, 25, 1, 1), thin, 4, 0);   // 细箭头端头之外
            rendered.CopyPixels(new Int32Rect(190, 105, 1, 1), thick, 4, 0); // 粗箭头端头之内

            bool thinIsBlank = thin[0] > 240 && thin[1] > 240 && thin[2] > 240;
            bool thickIsInk = thick[0] < 200 || thick[1] < 200 || thick[2] < 200;
            check("细箭头端头窄", thinIsBlank, $"B={thin[0]},G={thin[1]},R={thin[2]}");
            check("粗箭头端头宽", thickIsInk, $"B={thick[0]},G={thick[1]},R={thick[2]}");

            static ShapeAnnotation Arrow(double y, ArrowStyle style) => new(AnnotationKind.Arrow,
                new[] { new PointD(20, y), new PointD(220, y) })
            {
                Style = new AnnotationStyle(0xFF1B2430, 6, 1),
                ArrowStyle = style
            };

            var filledDoc = new AnnotationDocument(260, 160);
            filledDoc.Add(Arrow(80, ArrowStyle.Filled));
            var hollowDoc = new AnnotationDocument(260, 160);
            hollowDoc.Add(Arrow(80, ArrowStyle.Hollow));
            var filledBitmap = AnnotationRenderer.Render(white, filledDoc);
            var hollowBitmap = AnnotationRenderer.Render(white, hollowDoc);

            var shaft = new byte[4];
            var outline = new byte[4];
            filledBitmap.CopyPixels(new Int32Rect(150, 80, 1, 1), shaft, 4, 0);
            hollowBitmap.CopyPixels(new Int32Rect(150, 80, 1, 1), outline, 4, 0);
            bool shaftIsInk = shaft[0] < 200 || shaft[1] < 200 || shaft[2] < 200;
            bool outlineIsBlank = outline[0] > 240 && outline[1] > 240 && outline[2] > 240;
            check("箭头填充与空心可区分", shaftIsInk && outlineIsBlank,
                $"实心中心={shaft[0]} 空心中心={outline[0]}");

            var tailArea = new byte[4];
            var headArea = new byte[4];
            filledBitmap.CopyPixels(new Int32Rect(30, 85, 1, 1), tailArea, 4, 0);
            filledBitmap.CopyPixels(new Int32Rect(185, 85, 1, 1), headArea, 4, 0);
            bool tailBlank = tailArea[0] > 240 && tailArea[1] > 240 && tailArea[2] > 240;
            bool headInk = headArea[0] < 200 || headArea[1] < 200 || headArea[2] < 200;
            check("箭头尾部窄头部宽", tailBlank && headInk, $"尾={tailArea[0]} 头={headArea[0]}");

            // 存一张对照图：三种线宽的端头 + 三段折线 + 正心形号标。
            using var demo = new Bitmap(560, 240);
            using (var graphics = Graphics.FromImage(demo)) graphics.Clear(Color.White);
            var demoDocument = new AnnotationDocument(560, 240);
            demoDocument.Add(new ShapeAnnotation(AnnotationKind.Arrow, new[] { new PointD(30, 40), new PointD(240, 40) })
            {
                Style = new AnnotationStyle(0xFF1B2430, 1, 1)
            });
            demoDocument.Add(new ShapeAnnotation(AnnotationKind.Arrow, new[] { new PointD(30, 110), new PointD(240, 110) })
            {
                Style = new AnnotationStyle(0xFF1B2430, 6, 1)
            });
            demoDocument.Add(new ShapeAnnotation(AnnotationKind.Arrow, new[] { new PointD(30, 190), new PointD(240, 190) })
            {
                Style = new AnnotationStyle(0xFF1B2430, 16, 1)
            });
            demoDocument.Add(new ShapeAnnotation(AnnotationKind.Arrow, new[] { new PointD(30, 150), new PointD(240, 150) })
            {
                Style = new AnnotationStyle(0xFF1B2430, 6, 1),
                ArrowStyle = ArrowStyle.Hollow
            });
            demoDocument.Add(new ShapeAnnotation(AnnotationKind.Arrow,
                new[] { new PointD(300, 190), new PointD(420, 190), new PointD(420, 60) })
            {
                Style = new AnnotationStyle(0xFFFF6B5F, 5, 1),
                ArrowHead = ArrowHead.Both
            });
            demoDocument.Add(new NumberBadgeAnnotation
            {
                Number = 3,
                Center = new PointD(500, 90),
                FontSize = 26,
                Shape = BadgeShape.Heart,
                FillMode = BadgeFillMode.Outline,
                Style = new AnnotationStyle(0xFFFF6B5F, 16, 1)
            });

            string path = Path.Combine(ShotRoot, "arrow-head-widths.png");
            ImageUtil.SavePng(AnnotationRenderer.Render(ImageUtil.ToBitmapSource(demo), demoDocument), path);
            check("箭头端头对照图输出", File.Exists(path) && new FileInfo(path).Length > 500, "已生成对照图");
        }
        catch (Exception ex)
        {
            check("箭头端头随线宽缩放", false, ex.Message);
        }
    }

    /// <summary>编辑器撤销 / 重做：按钮与快捷键都要能把状态倒回去再拿回来。</summary>
    private static void CheckEditorUndoRedo(Action<string, bool, string?> check)
    {
        EditorWindow? window = null;
        try
        {
            using var source = new Bitmap(420, 300);
            using (var graphics = Graphics.FromImage(source)) graphics.Clear(Color.FromArgb(28, 34, 44));
            window = new EditorWindow(ImageUtil.ToBitmapSource(source), "undo-redo");

            var document = window.Canvas.Document;
            if (document is null)
            {
                check("编辑器撤销重做", false, "文档为空");
                return;
            }

            // 刚打开时没有历史：两个按钮都应该是置灰的，而不是亮着点了没反应。
            check("初始无可撤销/重做时按钮置灰",
                !window.UndoButton.IsEnabled && !window.RedoButton.IsEnabled,
                $"undoEnabled={window.UndoButton.IsEnabled} redoEnabled={window.RedoButton.IsEnabled}");

            var rect = document.Add(new ShapeAnnotation(AnnotationKind.Rectangle,
                new[] { new PointD(20, 20), new PointD(120, 80) }));
            window.Canvas.SelectAnnotation(rect);
            window.Canvas.Refresh();
            int afterDraw = document.Annotations.Count;

            window.UndoButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            int afterUndo = document.Annotations.Count;
            bool canRedoAfterUndo = document.CanRedo;
            bool redoEnabledAfterUndo = window.RedoButton.IsEnabled;

            window.RedoButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            int afterRedo = document.Annotations.Count;

            check("撤销按钮生效", afterDraw == 1 && afterUndo == 0, $"{afterDraw}→{afterUndo}");
            check("撤销后可重做", canRedoAfterUndo && redoEnabledAfterUndo, $"可用={redoEnabledAfterUndo}");
            check("重做按钮生效", afterRedo == 1, $"undo={afterUndo} redo={afterRedo}");

            // 文本类编辑（改样式）也要能重做，避免 EndEdit 把 redo 栈清掉。
            var badge = new NumberBadgeAnnotation { Number = 1, Center = new PointD(200, 120) };
            document.Add(badge);
            window.Canvas.SelectAnnotation(badge);
            window.Canvas.ApplyToSelection(annotation =>
            {
                if (annotation is NumberBadgeAnnotation b) b.Shape = BadgeShape.Heart;
            });
            window.UndoButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            window.RedoButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var restored = document.Annotations.OfType<NumberBadgeAnnotation>().FirstOrDefault();
            check("改样式后可重做", restored is not null && restored.Shape == BadgeShape.Heart,
                restored is null ? "号标丢失" : restored.Shape.ToString());

            // 清除全部：一次清空画布，可撤销回来，清空后按钮自己置灰。
            int beforeClear = document.Annotations.Count;
            bool clearEnabledBefore = window.ClearAllButton.IsEnabled;
            window.ClearAllButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            int afterClear = document.Annotations.Count;
            bool clearEnabledAfter = window.ClearAllButton.IsEnabled;
            window.UndoButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            int afterClearUndo = document.Annotations.Count;
            check("清除全部标记",
                beforeClear > 0 && afterClear == 0 && afterClearUndo == beforeClear
                && clearEnabledBefore && !clearEnabledAfter,
                $"{beforeClear}→{afterClear}→撤销{afterClearUndo} 可用={clearEnabledBefore}→{clearEnabledAfter}");
        }
        catch (Exception ex)
        {
            check("编辑器撤销重做", false, ex.Message);
        }
        finally
        {
            try
            {
                window?.Close();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>编辑器右侧面板与左侧工具联动；只有「选择」工具才显示调整框。</summary>
    private static void CheckEditorPanelSync(Action<string, bool, string?> check)
    {
        EditorWindow? window = null;
        try
        {
            using var source = new Bitmap(420, 300);
            using (var graphics = Graphics.FromImage(source)) graphics.Clear(Color.FromArgb(28, 34, 44));
            window = new EditorWindow(ImageUtil.ToBitmapSource(source), "panel-sync");

            var both = window.ArrowModePanel.Children.OfType<ToggleButton>().FirstOrDefault(chip => Equals(chip.Content, "双向"));
            both?.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            check("右侧箭头模式自动切工具",
                both is not null && window.Canvas.Tool == EditorTool.Arrow, window.Canvas.Tool.ToString());

            var heart = window.BadgePanel.Children.OfType<ToggleButton>().FirstOrDefault(chip => Equals(chip.Content, "心形"));
            heart?.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            check("右侧序号形状自动切工具",
                heart is not null && window.Canvas.Tool == EditorTool.Number && window.Canvas.BadgeShape == BadgeShape.Heart,
                window.Canvas.Tool + "/" + window.Canvas.BadgeShape);

            var document = window.Canvas.Document;
            if (document is null) return;

            var badge = new NumberBadgeAnnotation { Number = 1, Center = new PointD(100, 80) };
            document.Add(badge);
            window.Canvas.SelectAnnotation(badge);
            bool whileDrawing = window.Canvas.ShowsSelectionBox;

            window.SelectToolButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            bool whileSelecting = window.Canvas.ShowsSelectionBox;
            check("仅选择工具显示调整框", !whileDrawing && whileSelecting,
                $"drawing={whileDrawing} selecting={whileSelecting}");
        }
        catch (Exception ex)
        {
            check("右侧面板与工具联动", false, ex.Message);
        }
        finally
        {
            try
            {
                window?.Close();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>遮罩渲染回归：选区完全落在别的显示器上时不能抛「宽度和高度必须为非负值」。</summary>
    private static void CheckSelectionMaskRender(Action<string, bool, string?> check)
    {
        try
        {
            var mask = new SelectionMask
            {
                MonitorBounds = new PixelRect(0, 0, 320, 200),
                Scale = 1,
                Selection = new PixelRect(900, 640, 120, 60)
            };
            RenderElement(mask, 320, 200);

            mask.Selection = new PixelRect(120, 60, 150, 90);
            mask.Hover = new PixelRect(-50, -40, 80, 60);
            mask.Scale = 1.25;
            RenderElement(mask, 320, 200);

            mask.Selection = PixelRect.Empty;
            RenderElement(mask, 320, 200);

            check("跨屏选区遮罩不崩溃", true, null);
        }
        catch (Exception ex)
        {
            check("跨屏选区遮罩不崩溃", false, ex.Message);
        }
    }

    private static void RenderElement(FrameworkElement element, int width, int height)
    {
        element.Measure(new System.Windows.Size(width, height));
        element.Arrange(new System.Windows.Rect(0, 0, width, height));
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(element);
    }

    /// <summary>覆盖层工具条：图形 / 箭头 / 马赛克按钮存在，复制与精标用文字标签区分，整条工具条可渲染。</summary>
    private static void CheckSelectionToolbar(string shots, Action<string, bool, string?> check)
    {
        try
        {
            using var snapshot = DesktopSnapshot.Capture(false);
            var overlay = new SelectionOverlay(snapshot);
            var toolbar = new SelectionToolbarWindow();
            toolbar.Attach(overlay);

            if (toolbar.Content is not FrameworkElement content)
            {
                check("覆盖层工具条渲染", false, "无内容");
                return;
            }

            content.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            content.Arrange(new System.Windows.Rect(new System.Windows.Point(), content.DesiredSize));
            content.UpdateLayout();

            var labels = new List<string>();
            bool hasShape = false;
            bool hasArrow = false;
            bool hasMosaic = false;
            WalkVisuals(content, node =>
            {
                if (node is TextBlock text) labels.Add(text.Text);
                if (node is not ToggleButton toggle) return;
                if (Equals(toggle.Tag, OverlayAnnotateTool.Shape)) hasShape = true;
                if (Equals(toggle.Tag, OverlayAnnotateTool.Arrow)) hasArrow = true;
                if (Equals(toggle.Tag, OverlayAnnotateTool.Mosaic)) hasMosaic = true;
            });

            check("工具条有图形按钮", hasShape, null);
            check("工具条有箭头按钮", hasArrow, null);
            check("工具条有马赛克按钮", hasMosaic, null);
            check("工具条有回退与前进按钮", toolbar.HasHistoryButtons, null);
            check("回退前进初始不可用", !overlay.CanUndoAnnotations && !overlay.CanRedoAnnotations,
                $"undo={overlay.CanUndoAnnotations} redo={overlay.CanRedoAnnotations}");
            check("复制与精标有文字标签", labels.Contains("复制") && labels.Contains("精标"),
                string.Join("/", labels.Where(t => t is "复制" or "精标")));

            // 图形 / 箭头的子选项：合法值记住，乱写的值收敛回默认。
            overlay.SetAnnotateVariant(SelectionToolbarItems.Shape, SelectionToolbarItems.VariantLine);
            check("图形子选项可切换", overlay.ShapeVariant == SelectionToolbarItems.VariantLine, overlay.ShapeVariant);
            overlay.SetAnnotateVariant(SelectionToolbarItems.Shape, "乱写");
            check("图形子选项收敛到矩形", overlay.ShapeVariant == SelectionToolbarItems.VariantRectangle, overlay.ShapeVariant);

            // 画笔 / 马赛克滚轮：只改下一笔的笔刷大小，不改已画出的笔迹（领域单测另有断言）。
            double brushBefore = overlay.CurrentStrokeWidth;
            double mosaicBefore = overlay.CurrentMosaicWidth;
            int brushWheelNotices = 0;
            void OnBrushWheel(OverlayAnnotateTool tool, double width, bool mosaic) => brushWheelNotices++;
            overlay.BrushSizeChanged += OnBrushWheel;
            overlay.AdjustBrushSize(OverlayAnnotateTool.Pen, true);
            check("画笔滚轮只改下一笔线宽",
                Math.Abs(overlay.CurrentStrokeWidth - (brushBefore + 1)) < 0.001
                && Math.Abs(overlay.CurrentMosaicWidth - mosaicBefore) < 0.001,
                $"{overlay.CurrentStrokeWidth:0.##}/{overlay.CurrentMosaicWidth:0.##}");
            overlay.AdjustBrushSize(OverlayAnnotateTool.Mosaic, true);
            check("马赛克滚轮只改下一笔块大小",
                Math.Abs(overlay.CurrentMosaicWidth - (mosaicBefore + 1)) < 0.001
                && Math.Abs(overlay.CurrentStrokeWidth - (brushBefore + 1)) < 0.001,
                $"{overlay.CurrentMosaicWidth:0.##}");
            check("滚轮调整笔头有可见反馈事件", brushWheelNotices == 2, brushWheelNotices.ToString());

            // 到边界后继续滚不再触发反馈，避免浮层反复弹出；两笔头仍互不影响。
            for (int i = 0; i < 40; i++) overlay.AdjustBrushSize(OverlayAnnotateTool.Pen, true);
            int noticesAtMax = brushWheelNotices;
            overlay.AdjustBrushSize(OverlayAnnotateTool.Pen, true);
            check("笔头到边界后不再弹反馈",
                brushWheelNotices == noticesAtMax
                && Math.Abs(overlay.CurrentStrokeWidth - AnnotationEditing.MaxStrokeWidth) < 0.001,
                $"{brushWheelNotices}/{overlay.CurrentStrokeWidth:0.##}");
            overlay.BrushSizeChanged -= OnBrushWheel;

            // 增删 + 排序：只留 图形 / 复制 / 精标，三组各一个按钮 + 两条分隔线。
            var custom = SelectionToolbarItems.CreateDefault();
            foreach (var item in custom)
            {
                item.Visible = item.Id is SelectionToolbarItems.Copy or SelectionToolbarItems.Shape or SelectionToolbarItems.Refine;
            }

            var customOverlay = new SelectionOverlay(snapshot, custom);
            var customBar = new SelectionToolbarWindow();
            customBar.Attach(customOverlay, custom);
            int customCount = customBar.ButtonRow.Children.Count;
            check("工具条按配置增删排序", customCount == 5, customCount.ToString());
            customOverlay.Dispose();

            int width = (int)Math.Ceiling(content.ActualWidth);
            int height = (int)Math.Ceiling(content.ActualHeight);
            if (width <= 0 || height <= 0)
            {
                check("覆盖层工具条渲染", false, "布局尺寸为 0");
                return;
            }

            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            string path = Path.Combine(shots, "selection-toolbar.png");
            ImageUtil.SavePng(bitmap, path);
            check("覆盖层工具条渲染", File.Exists(path) && new FileInfo(path).Length > 800, $"{width}×{height}");

            overlay.Dispose();
        }
        catch (Exception ex)
        {
            check("覆盖层工具条渲染", false, ex.Message);
        }
    }

    private static void WalkVisuals(DependencyObject node, Action<DependencyObject> visit)
    {
        visit(node);
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            WalkVisuals(System.Windows.Media.VisualTreeHelper.GetChild(node, i), visit);
        }
    }

    /// <summary>画布交互冒烟：多段箭头、双击结束、直角吸附、橡皮只擦画笔。</summary>
    private static void CheckEditorInteractions(Action<string, bool, string?> check)
    {
        try
        {
            var document = new AnnotationDocument(400, 300);
            var canvas = new AnnotationCanvas
            {
                Document = document,
                Tool = EditorTool.Arrow,
                ArrowHead = ArrowHead.End
            };

            // 三次点击 → 三段折线（起点 + 两个顶点）
            canvas.BeginArrowDraft(new PointD(40, 40));
            canvas.AppendArrowPoint(new PointD(140, 40));
            canvas.AppendArrowPoint(new PointD(140, 120));
            bool drafting = canvas.HasArrowDraft && canvas.ArrowDraftPointCount >= 3;
            canvas.FinishArrowDraft();
            var arrow = document.Annotations.OfType<ShapeAnnotation>().FirstOrDefault(a => a.Kind == AnnotationKind.Arrow);
            check("多段箭头三击成折线", drafting && arrow is not null && arrow.Points.Count == 3,
                arrow is null ? "无箭头" : arrow.Points.Count.ToString());

            // 双击（点回上一顶点）结束草稿
            canvas.BeginArrowDraft(new PointD(200, 40));
            canvas.AppendArrowPoint(new PointD(260, 40));
            canvas.AppendArrowPoint(new PointD(260, 40), 2);
            check("双击结束箭头草稿", !canvas.HasArrowDraft, null);

            // 直角模式：每段横平竖直
            canvas.ArrowElbow = true;
            canvas.BeginArrowDraft(new PointD(40, 160));
            canvas.AppendArrowPoint(new PointD(140, 176));
            canvas.FinishArrowDraft();
            var elbow = document.Annotations.OfType<ShapeAnnotation>().Last(a => a.Kind == AnnotationKind.Arrow);
            check("直角箭头按横竖吸附", Math.Abs(elbow.Points[1].Y - 160) < 0.01 && Math.Abs(elbow.Points[1].X - 140) < 0.01,
                $"{elbow.Points[1].X:0},{elbow.Points[1].Y:0}");
            canvas.ArrowElbow = false;

            // 橡皮：只擦画笔，文本与箭头保留
            var pen = new ShapeAnnotation(AnnotationKind.Pen, new[] { new PointD(300, 200), new PointD(360, 200) });
            var text = new TextAnnotation { Origin = new PointD(40, 250), Text = "保留" };
            document.Add(pen);
            document.Add(text);
            canvas.EraseAt(new PointD(330, 200));
            check("橡皮擦掉画笔笔画", !document.Annotations.Contains(pen), null);
            check("橡皮不动文本与箭头",
                document.Annotations.Contains(text) && document.Annotations.OfType<ShapeAnnotation>().Any(a => a.Kind == AnnotationKind.Arrow), null);
        }
        catch (Exception ex)
        {
            check("画布交互冒烟", false, ex.Message);
        }
    }

    /// <summary>设置页即时生效：只改控件、不点任何按钮，防抖结束设置即写回。</summary>
    private static void CheckSettingsLiveApply(Action<string, bool, string?> check)
    {
        try
        {
            var paths = new Infrastructure.Storage.PathService();
            var settings = AppSettings.CreateDefault();
            settings.Normalize(paths.DefaultScreenshotDirectory, paths.DefaultVideoDirectory);
            var view = new SettingsView(settings, paths);

            string target = Path.Combine(paths.RootDirectory, "shots-smoke");
            view.ScreenshotDirBox.Text = target;
            view.CheckUpdateCheck.IsChecked = false;
            view.TrayColorRadio.IsChecked = true;
            view.TrayHintCheck.IsChecked = false;

            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(700),
                DispatcherPriority.Background,
                (_, _) => frame.Continue = false,
                Dispatcher.CurrentDispatcher);
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();

            bool ok = string.Equals(settings.ScreenshotDirectory, target, StringComparison.OrdinalIgnoreCase);
            check("设置改动即时生效", ok, ok ? target : "仍为 " + settings.ScreenshotDirectory);
            check("启动检查更新开关即时生效", !settings.CheckUpdatesOnStartup,
                settings.CheckUpdatesOnStartup.ToString());
            check("托盘图标与提示开关即时生效",
                settings.TrayIconMode == TrayIconModes.Color && settings.SuppressTrayHint,
                $"{settings.TrayIconMode} suppress={settings.SuppressTrayHint}");

            // 工具条配置区改成真机样式的图标按钮：每个按钮都是可点（显隐）、可拖（排序）的。
            int previewItems = view.ToolbarPreviewPanel.Children.OfType<Button>().Count(b => b.Tag is ToolbarItemSetting);
            check("工具条预览显示全部按钮", previewItems == SelectionToolbarItems.All.Length, previewItems.ToString());
            check("工具条预览含回退与前进",
                view.ToolbarPreviewPanel.Children.OfType<Button>().Count(b =>
                    b.Tag is ToolbarItemSetting item && item.Id is SelectionToolbarItems.Undo or SelectionToolbarItems.Redo) == 2,
                null);

            // 快捷键用键帽展示：Ctrl+Shift+G 应拆成三个圆角矩形。
            check("快捷键以键帽展示", view.GifHotkeyInput.KeyCapCount == 3, view.GifHotkeyInput.KeyCapCount.ToString());

            // 统一快捷键模式下 GIF / 录屏两行整体藏起来（不会注册，别让人以为能用）。
            view.HotkeyUnifiedRadio.IsChecked = true;
            check("统一模式隐藏 GIF/录屏快捷键行",
                view.GifHotkeyInput.Visibility == Visibility.Collapsed
                && view.GifHotkeyInputLabel.Visibility == Visibility.Collapsed
                && view.VideoHotkeyInput.Visibility == Visibility.Collapsed
                && view.VideoHotkeyInputLabel.Visibility == Visibility.Collapsed
                && view.CaptureHotkeyInput.Visibility == Visibility.Visible,
                $"{view.GifHotkeyInput.Visibility}/{view.VideoHotkeyInput.Visibility}");
            view.HotkeyIndividualRadio.IsChecked = true;
            check("独立模式恢复显示 GIF/录屏快捷键行",
                view.GifHotkeyInput.Visibility == Visibility.Visible
                && view.VideoHotkeyInput.Visibility == Visibility.Visible,
                $"{view.GifHotkeyInput.Visibility}/{view.VideoHotkeyInput.Visibility}");

            // 默认外观为白色（浅色）；文本字体有默认值。
            var defaults = AppSettings.CreateDefault();
            defaults.Normalize(paths.DefaultScreenshotDirectory, paths.DefaultVideoDirectory);
            check("默认外观为浅色", defaults.Theme == ThemeModes.Light, defaults.Theme);
            check("文本字体默认值", defaults.TextFontFamily == AppSettings.DefaultTextFontFamily, defaults.TextFontFamily);

            // 覆盖升级不会重置设置：主文件损坏时从上一次保存的备份恢复。
            string sandbox = Path.Combine(Path.GetTempPath(), "SnipTraceSettingsSmoke");
            try
            {
                if (Directory.Exists(sandbox)) Directory.Delete(sandbox, true);
                var sandboxPaths = new Infrastructure.Storage.PathService(sandbox);
                var store = new Infrastructure.Storage.SettingsStore(sandboxPaths);

                var first = AppSettings.CreateDefault();
                first.Theme = ThemeModes.Dark;
                first.TextFontFamily = "SimSun";
                store.Save(first);

                var second = AppSettings.CreateDefault();
                second.Theme = ThemeModes.Dark;
                second.TextFontFamily = "SimHei";
                store.Save(second); // 此时 .bak 保存的是第一份（SimSun）

                File.WriteAllText(sandboxPaths.SettingsFile, "{ 这不是合法 JSON");
                var recovered = store.Load();
                check("设置文件损坏时从备份恢复",
                    recovered.Theme == ThemeModes.Dark && recovered.TextFontFamily == "SimSun",
                    $"{recovered.Theme}/{recovered.TextFontFamily} warn={store.LastLoadWarning}");
            }
            finally
            {
                try
                {
                    if (Directory.Exists(sandbox)) Directory.Delete(sandbox, true);
                }
                catch (Exception)
                {
                }
            }

            // 快捷键按键录入：虚拟键码能反查回规范按键名（按键录入 → 文本 → 再解析要能对上）。
            check("快捷键按键名反查",
                HotkeyGesture.TryGetKeyName(0x47, out string g) && g == "G"
                && HotkeyGesture.TryGetKeyName(0x70, out string f1) && f1 == "F1"
                && HotkeyGesture.TryGetKeyName(0x0D, out string enter) && enter == "Enter"
                && HotkeyGesture.TryParse(new HotkeyGesture(HotkeyModifiers.Control, 0x47, g).ToDisplayString(), out var parsed)
                && parsed.VirtualKey == 0x47 && parsed.Modifiers == HotkeyModifiers.Control,
                "G / F1 / Enter");

            // 拖动排序与真实拖动共用 MoveToolbarItemTo：顺序要变、数量不变。
            string firstId = settings.SelectionToolbar[0].Id;
            view.MoveToolbarItemTo(0, 3);
            bool moved = settings.SelectionToolbar[3].Id == firstId
                         && settings.SelectionToolbar.Count == SelectionToolbarItems.All.Length;
            check("工具条预览拖动排序", moved, $"{firstId} → {settings.SelectionToolbar[3].Id}");

            // 离屏渲染整页（带深色底，方便看清浅色文字），便于人工核对「选区工具条」区块的排版。
            var backdrop = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0B, 0x0F, 0x14)),
                Child = view
            };
            backdrop.Measure(new System.Windows.Size(840, double.PositiveInfinity));
            backdrop.Arrange(new System.Windows.Rect(0, 0, 840, Math.Max(1, backdrop.DesiredSize.Height)));
            backdrop.UpdateLayout();

            int width = (int)Math.Ceiling(backdrop.ActualWidth);
            int height = (int)Math.Ceiling(backdrop.ActualHeight);
            if (width > 0 && height > 0)
            {
                var target2 = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                target2.Render(backdrop);
                string pagePath = Path.Combine(ShotRoot, "settings-page.png");
                ImageUtil.SavePng(target2, pagePath);
                check("设置页渲染", new FileInfo(pagePath).Length > 2000, $"{width}×{height}");
            }
        }
        catch (Exception ex)
        {
            check("设置改动即时生效", false, ex.Message);
        }
    }


    /// <summary>托盘的图标配色归一化，以及提示窗的「不再提示」按钮。</summary>
    private static void CheckTrayOptions(Action<string, bool, string?> check)
    {
        try
        {
            bool normalize = TrayIconModes.Normalize("color") == TrayIconModes.Color
                             && TrayIconModes.Normalize("Light") == TrayIconModes.Light
                             && TrayIconModes.Normalize(null) == TrayIconModes.Auto
                             && TrayIconModes.Normalize("weird") == TrayIconModes.Auto;

            var toast = new ToastWindow();
            bool actionInvoked = false;
            toast.ShowMessage("已最小化到托盘", "双击托盘图标可重新打开主窗口。", false, "不再提示",
                () => actionInvoked = true);

            bool hasAction = toast.ActionRow.Visibility == Visibility.Visible
                             && string.Equals(toast.ActionButton.Content as string, "不再提示", StringComparison.Ordinal);
            toast.ActionButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            toast.Close();

            check("托盘图标与提示选项", normalize && hasAction && actionInvoked,
                $"normalize={normalize} action={hasAction} invoked={actionInvoked}");
        }
        catch (Exception ex)
        {
            check("托盘图标与提示选项", false, ex.Message);
        }
    }

    /// <summary>托盘菜单文案必须跟随语言切换，而不是停留在构造时的默认语言。</summary>
    private static void CheckTrayLocalization(Action<string, bool, string?> check)
    {
        try
        {
            LanguageManager.Apply(LanguageModes.English);
            using var tray = new TrayService();
            var field = typeof(TrayService).GetField("_localizedItems",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var items = field?.GetValue(tray) as System.Collections.IEnumerable;

            static string? FindText(object? items)
            {
                if (items is not System.Collections.IEnumerable list) return null;
                foreach (var entry in list)
                {
                    var type = entry.GetType();
                    string? key = type.GetField("Item2")?.GetValue(entry) as string;
                    if (key == "区域截图")
                        return type.GetField("Item1")?.GetValue(entry) as System.Windows.Forms.ToolStripMenuItem is { } item
                            ? item.Text
                            : null;
                }
                return null;
            }

            string? english = FindText(items);
            LanguageManager.Apply(LanguageModes.SimplifiedChinese);
            string? chinese = FindText(items);

            check("托盘菜单语言切换",
                english == "Region capture" && chinese == "区域截图",
                $"en={english} zh={chinese}");
        }
        catch (Exception ex)
        {
            check("托盘菜单语言切换", false, ex.Message);
        }
        finally
        {
            LanguageManager.Apply(LanguageModes.SimplifiedChinese);
        }
    }

    /// <summary>八种语言都要有可用字典，切换后立即拿到对应译文。</summary>
    private static void CheckAllLanguages(Action<string, bool, string?> check)
    {
        try
        {
            var expected = new[]
            {
                (LanguageModes.English, "Capture"),
                (LanguageModes.SimplifiedChinese, "截图"),
                (LanguageModes.TraditionalChinese, "截圖"),
                (LanguageModes.Japanese, "スクリーンショット"),
                (LanguageModes.Korean, "캡처"),
                (LanguageModes.French, "Capture"),
                (LanguageModes.Spanish, "Captura"),
                (LanguageModes.Italian, "Cattura")
            };
            bool ok = true;
            string observed = string.Empty;
            foreach (var (code, capture) in expected)
            {
                LanguageManager.Apply(code);
                string actual = LanguageManager.T("截图");
                if (!string.Equals(actual, capture, StringComparison.Ordinal))
                {
                    ok = false;
                    observed += $"{code}:{actual} ";
                }
            }
            check("八种语言字典全部生效", ok, observed);
        }
        catch (Exception ex)
        {
            check("八种语言字典全部生效", false, ex.Message);
        }
        finally
        {
            LanguageManager.Apply(LanguageModes.SimplifiedChinese);
        }
    }

    /// <summary>八种语言的键集合必须与英文完全一致：缺项会让界面回落到英文或中文原文。</summary>
    private static void CheckLanguageParity(Action<string, bool, string?> check)
    {
        try
        {
            static HashSet<string> KeysOf(string code)
            {
                var dictionary = new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/Localization/Lang.{code}.xaml")
                };

                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (object key in dictionary.Keys) keys.Add(key?.ToString() ?? string.Empty);
                return keys;
            }

            HashSet<string> reference = KeysOf(LanguageModes.English);
            var problems = new List<string>();

            foreach (string code in new[]
            {
                LanguageModes.SimplifiedChinese,
                LanguageModes.TraditionalChinese,
                LanguageModes.Japanese,
                LanguageModes.Korean,
                LanguageModes.French,
                LanguageModes.Spanish,
                LanguageModes.Italian
            })
            {
                HashSet<string> keys = KeysOf(code);
                int lack = reference.Count(key => !keys.Contains(key));
                int extra = keys.Count(key => !reference.Contains(key));
                if (lack > 0 || extra > 0) problems.Add($"{code} 缺{lack}/多{extra}");
            }

            check("八种语言键值齐平", problems.Count == 0,
                problems.Count == 0 ? $"共 {reference.Count} 键" : string.Join("；", problems));
        }
        catch (Exception ex)
        {
            check("八种语言键值齐平", false, ex.Message);
        }
    }

    /// <summary>
    /// 每条译文里的格式串都必须能被 string.Format 解析，并且不能丢掉键里的占位符。
    /// 写坏一处（例如值里残留 XAML 转义「{}」）就会在状态栏抛 FormatException 把程序打崩。
    /// </summary>
    /// <summary>
    /// FFmpeg 后处理的参数拼装与降档梯度：不依赖本机装有 ffmpeg，离线即可断言。
    /// 真机行为（体积、微信实机效果）仍需手动验证。
    /// </summary>
    private static void CheckFfmpegOptimizers(Action<string, bool, string?> check)
    {
        try
        {
            string gif = string.Join(' ', FfmpegGifOptimizer.BuildArguments("in.mp4", "out.gif", 640, 256, 10));
            bool palette = gif.Contains("palettegen", StringComparison.Ordinal)
                           && gif.Contains("paletteuse", StringComparison.Ordinal)
                           && gif.Contains("fps=10", StringComparison.Ordinal)
                           && gif.Contains("min(640,iw)", StringComparison.Ordinal)
                           && gif.Contains("-loop 0", StringComparison.Ordinal);
            check("FFmpeg GIF 走调色板量化并限宽", palette, gif);

            var ladder = FfmpegGifOptimizer.Ladder;
            bool descending = ladder.Length >= 3;
            for (int index = 1; index < ladder.Length; index++)
            {
                if (ladder[index].MaxWidth > ladder[index - 1].MaxWidth) descending = false;
                if (ladder[index].MaxColors > ladder[index - 1].MaxColors) descending = false;
            }

            check("FFmpeg GIF 降档梯度单调", descending,
                string.Join(" → ", ladder.Select(step => $"{step.MaxWidth}px/{step.MaxColors}色/{step.Fps}fps")));

            string remux = string.Join(' ', FfmpegVideoOptimizer.BuildRemuxArguments("in.mp4", "out.mp4"));
            string encode = string.Join(' ', FfmpegVideoOptimizer.BuildReencodeArguments("in.mp4", "out.mp4"));
            bool video = remux.Contains("-c copy", StringComparison.Ordinal)
                         && remux.Contains("+faststart", StringComparison.Ordinal)
                         && encode.Contains("libx264", StringComparison.Ordinal)
                         && encode.Contains("-crf 20", StringComparison.Ordinal)
                         && encode.Contains("yuv420p", StringComparison.Ordinal);
            check("FFmpeg MP4 先重封装再重编码", video, remux);

            string missing = Path.Combine(Path.GetTempPath(), "snipTrace-no-such-" + Guid.NewGuid().ToString("N"), "ffmpeg.exe");
            string? resolved = FfmpegRunner.Resolve(missing);
            check("FFmpeg 无效路径不生效", !string.Equals(resolved, missing, StringComparison.OrdinalIgnoreCase),
                resolved ?? "未找到（本机没装 ffmpeg）");
        }
        catch (Exception ex)
        {
            check("FFmpeg 后处理参数", false, ex.Message);
        }
    }

    /// <summary>
    /// FFmpeg 真实链路：本机装了 ffmpeg 才跑（用 lavfi testsrc2 造源片），验证参数、进度解析、
    /// 临时文件与原子替换能跑通；没装时静默跳过，不影响自检结论。
    /// </summary>
    private static void CheckFfmpegPipeline(string root, Action<string, bool, string?> check)
    {
        string? ffmpeg = FfmpegRunner.Resolve(null);
        if (ffmpeg is null) return;

        try
        {
            var report = Task.Run(() => RunFfmpegPipelineAsync(ffmpeg, root)).GetAwaiter().GetResult();
            check("FFmpeg GIF 优化实测", report.GifOk, report.GifDetail);
            check("FFmpeg GIF 超限降档", report.LadderOk, report.LadderDetail);
            check("FFmpeg MP4 优化实测", report.VideoOk, report.VideoDetail);
            check("FFmpeg 进度解析", report.ProgressOk, report.ProgressDetail);
            check("FFmpeg 错误输入报错", report.Rejected, report.RejectedDetail);
        }
        catch (Exception ex)
        {
            check("FFmpeg 优化链路", false, ex.Message);
        }
    }

    private sealed record FfmpegPipelineReport(
        bool GifOk, string GifDetail,
        bool LadderOk, string LadderDetail,
        bool VideoOk, string VideoDetail,
        bool ProgressOk, string ProgressDetail,
        bool Rejected, string RejectedDetail);

    private static async Task<FfmpegPipelineReport> RunFfmpegPipelineAsync(string ffmpeg, string root)
    {
        string work = Path.Combine(root, "ffmpeg-e2e");
        try
        {
            if (Directory.Exists(work)) Directory.Delete(work, true);
        }
        catch (Exception)
        {
        }

        Directory.CreateDirectory(work);

        string source = Path.Combine(work, "source.mp4");
        string gifPath = Path.Combine(work, "out.gif");
        string videoPath = Path.Combine(work, "out.mp4");
        TimeSpan duration = TimeSpan.FromSeconds(3);

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await FfmpegRunner.RunAsync(ffmpeg, new[]
            {
                "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30:duration=3",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "28", "-pix_fmt", "yuv420p",
                source
            }, duration, null, timeout.Token);

            int maxPercent = 0;
            var gif = await FfmpegGifOptimizer.OptimizeAsync(ffmpeg, source, gifPath, 3 * 1024 * 1024, duration, work,
                percent =>
                {
                    if (percent > maxPercent) maxPercent = percent;
                }, timeout.Token);

            // 极小的目标体积逼它跑完整条降档梯度：进度百分比重置的次数就是降档次数。
            int restarts = 0;
            int previousPercent = -1;
            var retry = await FfmpegGifOptimizer.OptimizeAsync(ffmpeg, source, Path.Combine(work, "out-small.gif"),
                150 * 1024, duration, work,
                percent =>
                {
                    if (percent < previousPercent) restarts++;
                    previousPercent = percent;
                }, timeout.Token);

            var video = await FfmpegVideoOptimizer.OptimizeAsync(ffmpeg, source, videoPath, duration, work, null, timeout.Token);

            bool rejected = false;
            string rejectedDetail = "未抛异常";
            try
            {
                await FfmpegRunner.RunAsync(
                    ffmpeg,
                    new[] { "-i", Path.Combine(work, "missing.mp4"), Path.Combine(work, "never.mp4") },
                    TimeSpan.Zero,
                    null,
                    timeout.Token);
            }
            catch (InvalidOperationException ex)
            {
                rejected = true;
                rejectedDetail = ex.Message.Length > 90 ? ex.Message[..90] : ex.Message;
            }

            long sourceBytes = new FileInfo(source).Length;
            return new FfmpegPipelineReport(
                gif.Bytes > 0 && gif.Bytes <= 3 * 1024 * 1024 && !gif.OverLimit,
                $"{sourceBytes / 1024} KB → {gif.Bytes / 1024} KB（目标 ≤ 3072 KB）",
                retry.Bytes > 0 && retry.Bytes < gif.Bytes && (retry.Bytes <= 150 * 1024 || retry.OverLimit),
                $"上限 150 KB → {retry.Bytes / 1024} KB（超限={retry.OverLimit}），比常规档 {gif.Bytes / 1024} KB 更小，进度重置 {restarts} 次",
                video.Bytes > 1000 && File.Exists(videoPath),
                $"{sourceBytes / 1024} KB → {video.Bytes / 1024} KB{(video.Reencoded ? "（已重编码）" : "（重封装）")}",
                maxPercent > 0,
                $"进度回调最大 {maxPercent}%",
                rejected,
                rejectedDetail);
        }
        finally
        {
            try
            {
                Directory.Delete(work, true);
            }
            catch (Exception)
            {
            }
        }
    }

    private static void CheckFormatStrings(Action<string, bool, string?> check)
    {
        var problems = new List<string>();

        try
        {
            foreach (LanguageOption option in LanguageManager.Supported)
            {
                var dictionary = new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/Localization/Lang.{option.Code}.xaml")
                };

                foreach (object keyObject in dictionary.Keys)
                {
                    string key = keyObject?.ToString() ?? string.Empty;
                    if (!key.Contains('{')) continue;
                    if (dictionary[keyObject] is not string value) continue;

                    try
                    {
                        string.Format(value, "1", "2", "3");
                    }
                    catch (FormatException)
                    {
                        problems.Add($"{option.Code} 格式错误：{key}");
                        continue;
                    }

                    for (int index = 0; index < 3; index++)
                    {
                        string placeholder = "{" + index + "}";
                        if (key.Contains(placeholder, StringComparison.Ordinal)
                            && !value.Contains(placeholder, StringComparison.Ordinal))
                        {
                            problems.Add($"{option.Code} 丢占位符 {placeholder}：{key}");
                        }
                    }
                }
            }

            check("译文格式串可用", problems.Count == 0,
                problems.Count == 0 ? "8 种语言全部通过" : string.Join("；", problems.Take(3)));
        }
        catch (Exception ex)
        {
            check("译文格式串可用", false, ex.Message);
        }
    }

    /// <summary>更新检查的纯逻辑：tag 解析、版本比较、GitHub 响应解析（不联网）。</summary>
    private static void CheckUpdateService(Action<string, bool, string?> check)
    {
        try
        {
            var current = new Version(1, 0, 0);
            Version? patch = UpdateService.ParseTag("v1.0.1");
            Version? suffix = UpdateService.ParseTag("1.2.0-beta");
            Version? bare = UpdateService.ParseTag("2.0");

            bool newer = patch is not null && UpdateService.IsNewer(patch, current);
            bool same = patch is not null && !UpdateService.IsNewer(new Version(1, 0, 0), current);
            bool parseOk = patch is not null && patch.ToString(3) == "1.0.1"
                           && suffix is not null && suffix.ToString(3) == "1.2.0"
                           && bare is not null && bare.ToString(3) == "2.0.0";

            UpdateCheckResult parsed = UpdateService.ParseLatestRelease(
                "{\"tag_name\":\"v9.9.9\",\"html_url\":\"https://example.com/release\"}", current);
            UpdateCheckResult bad = UpdateService.ParseLatestRelease("{\"tag_name\":\"nightly\"}", current);

            // 仓库里的 tag 不一定是纯版本号：要跳过无关 tag，取能识别的最新版本。
            UpdateCheckResult fromReleases = UpdateService.ParseReleaseList(
                "[{\"tag_name\":\"SnipTrace\",\"html_url\":\"https://example.com/odd\"}," +
                "{\"tag_name\":\"v1.3.0\",\"html_url\":\"https://example.com/130\"}]", current);
            UpdateCheckResult fromTags = UpdateService.ParseTagList(
                "[{\"name\":\"SnipTrace\"},{\"name\":\"v2.1.0\"}]", current);

            check("更新检查版本解析",
                newer && same && parseOk && parsed.Succeeded && parsed.HasUpdate
                && parsed.LatestVersion == "9.9.9" && parsed.DownloadUrl == "https://example.com/release"
                && !bad.Succeeded
                && fromReleases.HasUpdate && fromReleases.LatestVersion == "1.3.0"
                && fromReleases.DownloadUrl == "https://example.com/130"
                && fromTags.HasUpdate && fromTags.LatestVersion == "2.1.0",
                $"newer={newer} same={same} parse={parseOk} latest={parsed.LatestVersion} bad={bad.Succeeded} " +
                $"list={fromReleases.LatestVersion} tags={fromTags.LatestVersion}");
        }
        catch (Exception ex)
        {
            check("更新检查版本解析", false, ex.Message);
        }
    }

    /// <summary>关于页：版本号来自程序集，并渲染一张整页图便于人工核对排版。</summary>
    private static void CheckAboutPage(string shots, Action<string, bool, string?> check)
    {
        try
        {
            var view = new AboutView();
            check("关于页版本信息", view.VersionText.Text.StartsWith("版本 ", StringComparison.Ordinal),
                view.VersionText.Text);

            var backdrop = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0B, 0x0F, 0x14)),
                Child = view
            };
            backdrop.Measure(new System.Windows.Size(780, double.PositiveInfinity));
            backdrop.Arrange(new System.Windows.Rect(0, 0, 780, Math.Max(1, backdrop.DesiredSize.Height)));
            backdrop.UpdateLayout();

            int width = (int)Math.Ceiling(backdrop.ActualWidth);
            int height = (int)Math.Ceiling(backdrop.ActualHeight);
            if (width <= 0 || height <= 0) return;

            var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            target.Render(backdrop);
            string path = Path.Combine(shots, "about-page.png");
            ImageUtil.SavePng(target, path);
            check("关于页渲染", File.Exists(path) && new FileInfo(path).Length > 2000, $"{width}×{height}");
        }
        catch (Exception ex)
        {
            check("关于页渲染", false, ex.Message);
        }
    }

    /// <summary>
    /// 主题切换必须真正替换画刷字典：MergedDictionaries 是逆序查找的，
    /// 只要合并列表里还留着一份旧的 Brushes.*.xaml，新主题就会被旧主题盖掉
    /// （表现为「选了浅色仍然是深色」）。
    /// </summary>
    private static void CheckThemeSwitch(Action<string, bool, string?> check)
    {
        try
        {
            ThemeManager.Apply(ThemeModes.Dark);
            System.Windows.Media.Color? dark =
                (Application.Current.TryFindResource("BgBrush") as System.Windows.Media.SolidColorBrush)?.Color;

            ThemeManager.Apply(ThemeModes.Light);
            System.Windows.Media.Color? light =
                (Application.Current.TryFindResource("BgBrush") as System.Windows.Media.SolidColorBrush)?.Color;

            int brushDictionaries = Application.Current.Resources.MergedDictionaries
                .Count(dictionary => (dictionary.Source?.OriginalString ?? string.Empty)
                    .Contains("Brushes.", StringComparison.OrdinalIgnoreCase));

            check("主题切换生效",
                dark is not null && light is not null && dark != light && brushDictionaries == 1,
                $"dark={dark} light={light} brushes={brushDictionaries}");

            // 恢复深色，避免影响后续界面的渲染断言。
            ThemeManager.Apply(ThemeModes.Dark);
        }
        catch (Exception ex)
        {
            check("主题切换生效", false, ex.Message);
        }
    }

    /// <summary>
    /// 浮窗圆角：这三个窗口已去掉 AllowsTransparency，圆角必须由窗口区域裁出来，
    /// 否则会退化成直角（或露出黑色底）。GetWindowRgn 返回 COMPLEXREGION(3) 说明区域生效。
    /// </summary>
    private static void CheckWindowFrame(Action<string, bool, string?> check)
    {
        Window? window = null;
        try
        {
            window = new ToastWindow();
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.Left = -4000;
            window.Top = -4000;
            window.Show();
            window.UpdateLayout();

            IntPtr handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            IntPtr probe = CreateRectRgn(0, 0, 0, 0);
            int regionType = GetWindowRgn(handle, probe);
            DeleteObject(probe);

            check("浮窗圆角区域", regionType == 3,
                $"regionType={regionType} {window.ActualWidth:0}×{window.ActualHeight:0}");
        }
        catch (Exception ex)
        {
            check("浮窗圆角区域", false, ex.Message);
        }
        finally
        {
            try
            {
                window?.Close();
            }
            catch (Exception)
            {
                // 冒烟窗口关闭失败不影响断言。
            }
        }
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern int GetWindowRgn(IntPtr hwnd, IntPtr region);

    /// <summary>UI 冒烟：离屏构建各浮动窗口并强制一次布局，覆盖 XAML 解析、样式引用与尺寸计算。</summary>
    private static void CheckWindowLayouts(string root, Action<string, bool, string?> check)
    {
        var factories = new (string Name, Func<Window> Create)[]
        {
            ("录制前控制条", () => new RecordSetupBar(RecordingKind.Gif)),
            ("录制中控制条", () => new RecordingControlBar(RecordingKind.Gif, 12)),
            ("录制预览窗口", () =>
            {
                var path = Path.Combine(root, "smoke.mp4");
                return new RecordingResultWindow(null, path, RecordingKind.Video, TimeSpan.FromSeconds(4), 1024);
            }),
            ("钉图窗口", () =>
            {
                using var source = new Bitmap(240, 160);
                return new PinWindow(ImageUtil.ToBitmapSource(source), "smoke");
            })
        };

        foreach (var (name, create) in factories)
        {
            Window? window = null;
            try
            {
                window = create();
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.ShowInTaskbar = false;
                window.ShowActivated = false;
                window.Left = -4000;
                window.Top = -4000;
                window.Show();
                window.UpdateLayout();
                double width = window.ActualWidth;
                double height = window.ActualHeight;
                check(name + " 布局", width > 120 && height > 30, $"{width:0}×{height:0}");
            }
            catch (Exception ex)
            {
                check(name + " 布局", false, ex.Message + " @ " + ex.StackTrace?.Split('\n')[0]);
            }
            finally
            {
                try
                {
                    window?.Close();
                }
                catch (Exception)
                {
                }
            }
        }
    }

    private static bool Near(Color actual, Color expected)
        => Math.Abs(actual.R - expected.R) <= 10 && Math.Abs(actual.G - expected.G) <= 10 && Math.Abs(actual.B - expected.B) <= 10;

    private static bool ContainsLoopBlock(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        byte[] marker = "NETSCAPE2.0"u8.ToArray();
        for (int i = 0; i < bytes.Length - marker.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < marker.Length; j++)
            {
                if (bytes[i + j] != marker[j])
                {
                    match = false;
                    break;
                }
            }

            if (match) return true;
        }

        return false;
    }
}
