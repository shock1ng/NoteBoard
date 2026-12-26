using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private readonly Dictionary<uint, PdfPageView> pageViews = new Dictionary<uint, PdfPageView>();
        private readonly Dictionary<uint, PdfPageView> detachedPages = new Dictionary<uint, PdfPageView>();
        private IEnumerable<PdfPageView> AllInkPages => pageViews.Values.Concat(detachedPages.Values);
        private bool layoutIsContinuous;
        private bool positioningViewport;
        private bool renderingViewport;
        private int renderRevision;
        private uint viewportPage;
        private uint viewportFirst;
        private uint viewportLast;
        private float viewportZoom;

        private PdfPageView SelectedPage => pageViews.TryGetValue(pageIndex, out var page) ? page : null;
        private InkStore inkStore => SelectedPage?.Ink;
        private string currentInkKey => SelectedPage?.InkKey;

        private async Task ShowPageAsync(PdfDocumentSession document, uint index, bool fit, bool quickPreview = false)
        {
            bool sameDocument = session == document;
            var existing = sameDocument && pageViews.TryGetValue(index, out var found) ? found : null;
            var size = existing?.PdfSize ?? document.GetPageSize(index);
            double height = GetPageHeight(size);
            var targetZoom = fit ? GetFitZoom(height) : Viewer.ZoomFactor;
            uint width = PdfDocumentSession.GetRenderWidth(size,
                quickPreview ? FirstPreviewWidth : Math.Max(480, ReferenceWidth * targetZoom), RasterizationScale);
            var bitmap = existing?.Raster.Source as BitmapImage;
            if (bitmap != null)
                width = existing.RasterWidth;
            else
            {
                bitmap = await document.GetPreviewAsync(index, width);
                width = document.PreviewWidth;
            }

            CancelMark();
            renderRevision++;
            positioningViewport = true;
            try
            {
                bool reset = !sameDocument || continuousMode != layoutIsContinuous ||
                    (!continuousMode && index != pageIndex);
                session = document;
                if (reset)
                {
                    if (sameDocument)
                    {
                        foreach (var mounted in pageViews.Values)
                            RetainDraft(mounted);
                    }
                    else
                        detachedPages.Clear();
                    pageViews.Clear();
                    layoutIsContinuous = continuousMode;
                    ContinuousLayout.Configure(continuousMode ? document.PageCount : 1, ReferenceWidth,
                        continuousMode ? GetPageHeight(document.GetPageSize(0)) : height);
                    Viewer.VerticalContentAlignment = continuousMode ? VerticalAlignment.Top : VerticalAlignment.Center;
                }

                var page = GetOrCreatePage(document, index, size);
                SetPageBitmap(page, bitmap, width);
                SelectPage(index);
                fitting = fit;
                PageTotal.Text = "/ " + document.PageCount.ToString(System.Globalization.CultureInfo.CurrentCulture);
                Viewer.Visibility = Visibility.Visible;
                PositionPage(page, fit ? targetZoom : (float?)null);
            }
            finally
            {
                positioningViewport = false;
            }
        }

        private void PositionPage(PdfPageView page, float? zoom)
        {
            bool wasPositioning = positioningViewport;
            positioningViewport = true;
            try
            {
                Viewer.UpdateLayout();
                UpdatePdfLayoutWidth();
                Viewer.UpdateLayout();
                double offset = continuousMode
                    ? Math.Max(0, (ContinuousLayout.GetPageOffset(page.Index) - 24) * (zoom ?? Viewer.ZoomFactor))
                    : 0;
                Viewer.ChangeView(0, offset, zoom, true);
                viewportPage = page.Index;
                viewportZoom = Viewer.ZoomFactor;
                ReadVisibleRange(out viewportFirst, out viewportLast);
                UpdateZoomLabel();
            }
            finally
            {
                positioningViewport = wasPositioning;
            }
            QueueRender();
        }

        private void UpdatePdfLayoutWidth()
        {
            if (Viewer == null || ContinuousLayout == null)
                return;

            double zoom = Math.Max(0.1, Viewer.ZoomFactor);
            double viewport = Viewer.ViewportWidth;
            if (!(viewport > 0) && ViewerHost != null)
                viewport = ViewerHost.ActualWidth - Viewer.Margin.Left - Viewer.Margin.Right;
            if (!(viewport > 0))
                return;

            // ScrollViewer measures horizontally with infinity. Give the
            // document panel a minimum unzoomed width equal to the visible
            // viewport so its page can be centered in the actual reading area,
            // including the space reserved for the ink toolbar.
            ContinuousLayout.MinWidth = viewport / zoom;
        }

        private static double GetPageHeight(Size size)
        {
            double height = ReferenceWidth * size.Height / size.Width;
            if (!(height > 0) || double.IsInfinity(height))
                throw new WorkspaceActionException("此页的尺寸无效。");
            return height;
        }

        private PdfPageView GetOrCreatePage(PdfDocumentSession document, uint index, Size size)
        {
            if (pageViews.TryGetValue(index, out var view))
                return view;

            if (detachedPages.TryGetValue(index, out view))
            {
                detachedPages.Remove(index);
                MountPage(view);
                ApplyInkSettings(view);
                UpdatePageInput(view);
                return view;
            }

            view = new PdfPageView(index, size, GetPageHeight(size));
            var page = view;
            view.Ink.Changed += (sender, args) => OnPageInkChanged(page);
            view.TextLayer.Tapped += (sender, args) => TextLayer_Tapped(page, args);
            var strokeInput = view.InkSurface.InkPresenter.StrokeInput;
            strokeInput.StrokeStarted += (sender, args) => page.Inking = true;
            strokeInput.StrokeEnded += (sender, args) => page.Inking = false;
            strokeInput.StrokeCanceled += (sender, args) => page.Inking = false;
            view.MarkInput.PointerPressed += Mark_PointerPressed;
            view.MarkInput.PointerMoved += Mark_PointerMoved;
            view.MarkInput.PointerReleased += Mark_PointerReleased;
            view.MarkInput.PointerCanceled += Mark_PointerCanceled;
            view.MarkInput.PointerCaptureLost += Mark_PointerCanceled;
            ApplyInkSettings(view);
            UpdatePageInput(view);

            MountPage(view);
            _ = RestorePageInkAsync(document, view);
            return view;
        }

        private void MountPage(PdfPageView view)
        {
            uint slot = continuousMode ? view.Index : 0;
            ContinuousLayout.SetPageHeight(slot, view.Height);
            ContinuousLayout.SetPage(slot, view);
            pageViews.Add(view.Index, view);
        }

        private void RetainDraft(PdfPageView view)
        {
            if (!view.Ink.IsDirty)
                return;
            view.Raster.Source = null;
            view.RasterWidth = 0;
            detachedPages[view.Index] = view;
        }

        private async Task RestorePageInkAsync(PdfDocumentSession document, PdfPageView view)
        {
            try
            {
                var key = await document.GetInkKeyAsync();
                if (!IsMounted(document, view))
                    return;
                var strokes = await view.Ink.ReadStrokesAsync(key, view.Index, forEditing: true);
                var notes = await InkStore.ReadTextAsync(key, view.Index, forEditing: true);
                if (!IsMounted(document, view))
                    return;
                view.Ink.ActivatePage(key, view.Index, strokes, notes);
                view.InkKey = key;
                UpdatePageInput(view);
                if (showingPdf && pageIndex == view.Index)
                {
                    if (StatusText.Text == LoadingNotes)
                        StatusText.Text = HasUnsavedChanges ? UnsavedChanges : NotesSaved;
                    UpdateControls();
                }
            }
            catch (Exception)
            {
                view.NotesFailed = true;
                if (showingPdf && IsMounted(document, view) && pageIndex == view.Index)
                    StatusText.Text = "无法加载批注。";
            }
        }

        private bool IsMounted(PdfDocumentSession document, PdfPageView view) =>
            document == session && pageViews.TryGetValue(view.Index, out var mounted) && ReferenceEquals(view, mounted);

        private void SelectPage(uint index)
        {
            if (pageIndex != index)
                CancelMark();
            pageIndex = session.LastPage = index;
            PageNumber.Text = (index + 1).ToString(System.Globalization.CultureInfo.CurrentCulture);
            var page = SelectedPage;
            if (StatusText.Text != SaveNotesError)
                StatusText.Text = page?.NotesFailed == true ? "无法加载批注。" :
                    page?.InkKey != null ? (HasUnsavedChanges ? UnsavedChanges : NotesSaved) : LoadingNotes;
            UpdateControls();
        }

        private void UpdatePageInput(PdfPageView page)
        {
            bool ready = showingPdf && !busy && page.InkKey != null && page.RasterWidth != 0;
            page.InkSurface.IsHitTestVisible = page.InkSurface.InkPresenter.IsInputEnabled =
                ready && !IsMarkTool && tool != RadialInkCommand.Pan && tool != RadialInkCommand.Text;
            page.TextLayer.IsHitTestVisible = ready && tool == RadialInkCommand.Text;
            page.MarkInput.IsHitTestVisible = ready && (IsMarkTool || tool == RadialInkCommand.Pan);
        }

        private void OnPageInkChanged(PdfPageView page)
        {
            if (!IsMounted(session, page))
                return;
            if (page == markView && selectedMark != null && !page.Ink.Strokes.Contains(selectedMark.Stroke))
                CancelMark();
            if (page.DisplayedNotes != page.Ink.Notes)
            {
                page.TextLayer.Children.Clear();
                AddTextNotes(page.TextLayer, page.Ink.Notes, page.Height);
                page.DisplayedNotes = page.Ink.Notes;
            }
            if (page.Ink.IsDirty)
            {
                if (showingPdf && !busy && pageIndex != page.Index)
                    SelectPage(page.Index);
                saveTimer.Stop();
                if (autoSave)
                    saveTimer.Start();
                else
                    StatusText.Text = UnsavedChanges;
            }
            else if (StatusText.Text == UnsavedChanges && !HasUnsavedChanges)
                StatusText.Text = NotesSaved;
            if (pageIndex == page.Index)
                UpdateControls();
        }

        private async Task SaveAllPageInkAsync()
        {
            var document = session;
            foreach (var page in AllInkPages.Where(page => page.Ink.IsDirty).ToArray())
            {
                if (document != null && page.InkKey != null && !PdfNoteSource.Known(page.InkKey))
                    await new PdfNoteSource { Key = page.InkKey, Name = document.File.Name, PageCount = document.PageCount }.RememberAsync();
                await page.Ink.SaveAsync();
                if (!page.Ink.IsDirty && detachedPages.TryGetValue(page.Index, out var draft) && draft == page)
                    detachedPages.Remove(page.Index);
            }
        }

        private void ReadVisibleRange(out uint first, out uint last)
        {
            if (!continuousMode)
            {
                first = last = pageIndex;
                return;
            }
            double top = Viewer.VerticalOffset / Viewer.ZoomFactor;
            double bottom = (Viewer.VerticalOffset + Viewer.ViewportHeight) / Viewer.ZoomFactor;
            first = ContinuousLayout.GetPageAt(top);
            last = ContinuousLayout.GetPageAt(Math.Max(top, bottom - 1));
        }

        private void Viewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            UpdateZoomLabel();
            if (!showingPdf || positioningViewport || busy || session == null || e.IsIntermediate)
                return;

            float zoom = Viewer.ZoomFactor;
            bool zoomChanged = Math.Abs(zoom - viewportZoom) > 0.001;
            uint center = continuousMode ? ContinuousLayout.GetPageAt(
                (Viewer.VerticalOffset + Viewer.ViewportHeight / 2) / zoom) : pageIndex;
            ReadVisibleRange(out uint first, out uint last);
            bool rangeChanged = center != viewportPage || first != viewportFirst || last != viewportLast;
            if (center != viewportPage && markPointer == null)
                SelectPage(center);
            viewportPage = center;
            viewportFirst = first;
            viewportLast = last;
            viewportZoom = zoom;
            if (fitting && zoomChanged && SelectedPage is PdfPageView page &&
                Math.Abs(zoom - GetFitZoom(page.Height)) > 0.015)
                fitting = false;
            if (rangeChanged || zoomChanged)
            {
                if (zoomChanged)
                {
                    UpdatePdfLayoutWidth();
                    if (selectedMark != null && !markPointer.HasValue)
                        ShowMarkHandles(selectedMark.Points);
                }
                QueueRender();
            }
            QueueWorkspaceState();
        }

        private void QueueRender()
        {
            if (!showingPdf || session == null || busy)
                return;
            renderRevision++;
            renderTimer.Stop();
            renderTimer.Start();
        }

        private async void RenderTimer_Tick(object sender, object e)
        {
            renderTimer.Stop();
            if (!showingPdf || session == null || busy)
                return;
            if (renderingViewport || panPointer.HasValue)
            {
                renderTimer.Start();
                return;
            }

            var document = session;
            int revision = renderRevision;
            renderingViewport = true;
            try
            {
                double zoom = Viewer.ZoomFactor;
                uint center = continuousMode ? viewportPage : pageIndex;
                ReadVisibleRange(out uint first, out uint last);
                uint from = center;
                uint to = center;
                if (continuousMode)
                {
                    uint radius = (uint)preloadPages;
                    uint maximumRadius = Math.Max(radius, 8);
                    from = Math.Max(center > maximumRadius ? center - maximumRadius : 0,
                        Math.Min(first, center > radius ? center - radius : 0));
                    to = Math.Min(document.PageCount - 1, Math.Min(center + maximumRadius, Math.Max(last, center + radius)));
                }

                // Materialize the visible window without replacing its existing bitmaps or ink editors.
                var candidates = new List<PdfPageView>();
                double oldAnchor = ContinuousLayout.GetPageOffset(continuousMode ? first : 0);
                for (uint index = from; index <= to; index++)
                {
                    try
                    {
                        candidates.Add(pageViews.TryGetValue(index, out var existing)
                            ? existing : GetOrCreatePage(document, index, document.GetPageSize(index)));
                    }
                    catch (Exception)
                    {
                        // A bad neighbor must not block other pages.
                    }
                }
                AdjustViewportAnchor(first, oldAnchor, zoom);
                foreach (var view in pageViews.Values.ToArray())
                {
                    if ((view.Index < from || view.Index > to) && view.Index != pageIndex &&
                        !view.Inking && view != markView)
                    {
                        RetainDraft(view);
                        ContinuousLayout.RemovePage(view.Index);
                        pageViews.Remove(view.Index);
                    }
                }

                foreach (var page in candidates.OrderBy(view => Math.Abs((long)view.Index - center)))
                {
                    if (!showingPdf || revision != renderRevision || busy || document != session)
                        return;
                    bool visible = page.Index >= first && page.Index <= last;
                    double requested = Math.Max(480, ReferenceWidth * zoom);
                    if (!visible)
                        requested = Math.Min(requested, 900);
                    uint width = PdfDocumentSession.GetRenderWidth(page.PdfSize, requested, RasterizationScale);
                    if (width <= page.RasterWidth || (page.RasterWidth != 0 && width < page.RasterWidth * 1.10))
                        continue;
                    try
                    {
                        var bitmap = await document.RenderAsync(page.Index, width);
                        if (IsMounted(document, page) && width > page.RasterWidth)
                            SetPageBitmap(page, bitmap, width);
                    }
                    catch (Exception)
                    {
                        // Keep any existing bitmap when rendering fails.
                    }
                }
            }
            finally
            {
                renderingViewport = false;
            }
        }

        private void AdjustViewportAnchor(uint first, double oldAnchor, double zoom)
        {
            if (!continuousMode)
                return;
            double delta = (ContinuousLayout.GetPageOffset(first) - oldAnchor) * zoom;
            if (Math.Abs(delta) < 0.5)
                return;
            double offset = Viewer.VerticalOffset;
            positioningViewport = true;
            try
            {
                Viewer.UpdateLayout();
                Viewer.ChangeView(null, Math.Max(0, offset + delta), null, true);
            }
            finally
            {
                positioningViewport = false;
            }
        }

        private void SetPageBitmap(PdfPageView page, BitmapImage bitmap, uint width)
        {
            page.Raster.Source = bitmap;
            page.RasterWidth = width;
            UpdatePageInput(page);
        }

        private sealed class PdfPageView : Grid
        {
            internal PdfPageView(uint index, Size size, double height)
            {
                Index = index;
                PdfSize = size;
                Height = height;
                Background = new SolidColorBrush(Colors.White);
                Raster = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
                InkSurface = new InkCanvas { IsHitTestVisible = false };
                AutomationProperties.SetName(InkSurface, $"第 {index + 1} 页批注画布");
                Ink = new InkStore(InkSurface.InkPresenter);
                MarkInput = new Grid { Background = new SolidColorBrush(Colors.Transparent), IsHitTestVisible = false, Tag = this };
                MarkPreview = new Polyline
                {
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false
                };
                MarkInput.Children.Add(MarkPreview);
                MarkInput.Children.Add(MarkHandles);
                Children.Add(Raster);
                Children.Add(TextLayer);
                Children.Add(InkSurface);
                Children.Add(MarkInput);
            }

            internal uint Index { get; }
            internal Size PdfSize { get; }
            internal InkCanvas InkSurface { get; }
            internal InkStore Ink { get; }
            internal Canvas TextLayer { get; } = new Canvas { Background = new SolidColorBrush(Colors.Transparent) };
            internal PdfTextNote[] DisplayedNotes { get; set; }
            internal Image Raster { get; }
            internal Grid MarkInput { get; }
            internal Polyline MarkPreview { get; }
            internal Canvas MarkHandles { get; } = new Canvas { IsHitTestVisible = false };
            internal string InkKey { get; set; }
            internal bool NotesFailed { get; set; }
            internal uint RasterWidth { get; set; }
            internal bool Inking { get; set; }
        }
    }
}
