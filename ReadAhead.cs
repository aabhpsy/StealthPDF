using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Docnet.Core;
using Docnet.Core.Models;

namespace StealthPDF
{
    // Faster page turns: once a page is on screen in Single or Two-Page view, the pages next to it are
    // drawn in the background into the tab's render cache, so Page Down, the arrow keys or a click in
    // the page list show the next page at once instead of waiting for PDFium. The next page goes
    // first, because people mostly read forwards. Idea borrowed from Darkline ("read ahead, in a queue
    // that never delays a click"); no code copied.
    public partial class MainWindow
    {
        private CancellationTokenSource? _readAheadCts;
        private const int ReadAheadMaxPixels = 3072;

        /// <summary>
        /// Draws one page the way the primary tile shows it: unrotated from the working file, dark pages
        /// applied when <paramref name="dark"/>, then turned by <paramref name="rot"/>. The bitmap is
        /// frozen, so it can be built on any thread. Null when PDFium gives nothing.
        /// </summary>
        private static BitmapSource? RasterizePrimary(string file, int pageIndex, int scaledMax, int rot, bool dark,
                                                      CancellationToken ct = default)
        {
            using var docReader = DocLib.Instance.GetDocReader(file, new PageDimensions(scaledMax, scaledMax));
            if (ct.IsCancellationRequested) return null;
            using var pageReader = docReader.GetPageReader(pageIndex);
            if (ct.IsCancellationRequested) return null;
            int width  = pageReader.GetPageWidth();
            int height = pageReader.GetPageHeight();
            var rawBytes = pageReader.GetImage();
            if (width <= 0 || height <= 0 || rawBytes == null || rawBytes.Length == 0) return null;
            if (dark)
                DarkPaper.Apply(rawBytes, width, height, DarkPaper.PictureRects(file, pageIndex, width, height));
            // The temp file has /Rotate stripped so Docnet renders unrotated (no clipping); rotate
            // the pixel buffer to match the visual.
            if (rot != 0)
                (rawBytes, width, height) = RotateBitmap(rawBytes, width, height, rot);
            if (width <= 0 || height <= 0 || rawBytes == null || rawBytes.Length == 0) return null;
            // Bake the bitmap DPI from the canonical render-dim size (longest side -> 2048 DIP, the
            // SAME zoom-independent basis continuous and the secondary tiles use) so the extra pixels
            // display within a fixed DIP area regardless of zoom. LayoutTransform supplies the zoom.
            double bLongest = Math.Max(1, Math.Max(width, height));
            int bw = Math.Max(1, (int)Math.Round(2048.0 * width  / bLongest));
            int bh = Math.Max(1, (int)Math.Round(2048.0 * height / bLongest));
            var wb = new WriteableBitmap(width, height, 96.0 * width / bw, 96.0 * height / bh, PixelFormats.Bgra32, null);
            wb.WritePixels(new Int32Rect(0, 0, width, height), rawBytes, width * 4, 0);
            wb.Freeze();
            return wb;
        }

        // Called after a primary page is shown. Starts a low-priority background pass for its
        // neighbours; a newer page turn cancels it, and a page already cached is skipped.
        // Stops a read-ahead pass whose pages would be thrown away (another tab, a reload, a new look),
        // so it doesn't hold up the next page that is actually wanted.
        private void CancelReadAhead()
        {
            _readAheadCts?.Cancel();
            _readAheadCts = null;
        }

        private void QueueReadAhead(int pageIndex, int scaledMax)
        {
            CancelReadAhead();
            if (_doc is null || _currentFile is null || _active is null) return;
            if (_viewMode != ViewMode.Single && _viewMode != ViewMode.TwoPage) return;
            // Zoomed far in, one page bitmap is tens of megabytes: draw it when it's asked for instead.
            if (scaledMax > ReadAheadMaxPixels) return;

            int step = _viewMode == ViewMode.TwoPage ? 2 : 1;   // Two-Page turns a whole spread
            int count = _doc.PageCount;
            var targets = new List<int>(2);
            if (pageIndex + step < count) targets.Add(pageIndex + step);
            if (pageIndex - step >= 0)    targets.Add(pageIndex - step);
            if (targets.Count == 0) return;

            var rotations = new Dictionary<int, int>();
            foreach (int t in targets)
                rotations[t] = _pageRotations.TryGetValue(t, out int r) ? r : 0;

            var cts = new CancellationTokenSource();
            _readAheadCts = cts;
            var session = _active;
            string file = _currentFile;
            bool dark = DarkPaper.Enabled;

            var worker = new Thread(() =>
            {
                try
                {
                    // Let the page just shown finish its own work (links, neighbour tiles) first. The
                    // previous page waits longer, so quick Page Downs never queue behind it.
                    for (int n = 0; n < targets.Count; n++)
                    {
                        int t = targets[n];
                        Thread.Sleep(t > pageIndex ? 120 : 400);
                        if (cts.IsCancellationRequested) return;
                        int rot = rotations[t];
                        if (TryGetCachedRender(session, t, scaledMax, rot) != null) continue;
                        var bmp = RasterizePrimary(file, t, scaledMax, rot, dark, cts.Token);
                        if (bmp == null || cts.IsCancellationRequested) continue;
                        int page = t;
                        // Store on the UI thread, where reloads and the dark-pages toggle clear the cache,
                        // and only if nothing changed meanwhile: same working file in that tab, same look.
                        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, (Action)(() =>
                        {
                            // Only for the tab still in front, in a view that uses primary pages, so a tab
                            // left behind (or dropped from the render cache) isn't filled again.
                            if (cts.IsCancellationRequested || dark != DarkPaper.Enabled) return;
                            if (!ReferenceEquals(session, _active) || _currentFile != file) return;
                            if (_viewMode != ViewMode.Single && _viewMode != ViewMode.TwoPage) return;
                            CacheRender(session, page, scaledMax, rot, bmp);
                        }));
                    }
                }
                catch
                {
                    // Reading ahead is only a speed-up: a failure here (file closed, page gone) costs
                    // nothing, the page is simply drawn when it is opened.
                }
            })
            {
                // Normal priority: it shares PDFium's lock with the page on screen, and a starved
                // holder would make the next turn wait.
                IsBackground = true,
                Name = "StealthPDF read-ahead",
            };
            worker.Start();
        }
    }
}
