using System;
using System.Collections.Generic;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace JohnnyboardPdf
{
    public sealed class ContinuousPdfLayout : Panel
    {
        private const double PageGap = 24;
        private readonly Dictionary<uint, UIElement> pages = new Dictionary<uint, UIElement>();
        private readonly PageOffsets offsets = new PageOffsets();
        private double pageWidth;

        public void Configure(uint pageCount, double referenceWidth, double estimatedPageHeight)
        {
            if (!IsPositiveFinite(referenceWidth))
            {
                throw new ArgumentOutOfRangeException(nameof(referenceWidth));
            }
            if (!IsPositiveFinite(estimatedPageHeight))
            {
                throw new ArgumentOutOfRangeException(nameof(estimatedPageHeight));
            }

            pageWidth = referenceWidth;
            offsets.Reset(pageCount, estimatedPageHeight);
            pages.Clear();
            Children.Clear();
            InvalidateMeasure();
        }

        public void SetPageHeight(uint index, double height)
        {
            RequirePage(index);
            if (IsPositiveFinite(height) && offsets.SetHeight(index, height))
            {
                InvalidateMeasure();
            }
        }

        public double GetPageHeight(uint index)
        {
            RequirePage(index);
            return offsets.GetHeight(index);
        }

        public double GetPageOffset(uint index)
        {
            RequirePage(index);
            return offsets.GetOffset(index);
        }

        public uint GetPageAt(double unzoomedOffset) => offsets.GetPageAt(unzoomedOffset);

        public void SetPage(uint index, UIElement element)
        {
            RequirePage(index);
            if (element == null) throw new ArgumentNullException(nameof(element));
            if (pages.TryGetValue(index, out var existing))
            {
                if (ReferenceEquals(existing, element)) return;
                Children.Remove(existing);
            }

            Children.Add(element);
            pages[index] = element;
        }

        public void RemovePage(uint index)
        {
            if (pages.TryGetValue(index, out var element))
            {
                Children.Remove(element);
                pages.Remove(index);
            }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            if (offsets.Count == 0) return new Size(0, 0);

            foreach (var page in pages)
            {
                page.Value.Measure(new Size(pageWidth, offsets.GetHeight(page.Key)));
            }
            return new Size(pageWidth + 2 * PageGap, offsets.Extent);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            double left = Math.Max(PageGap, (finalSize.Width - pageWidth) / 2);
            foreach (var page in pages)
            {
                page.Value.Arrange(new Rect(left, offsets.GetOffset(page.Key), pageWidth, offsets.GetHeight(page.Key)));
            }
            return finalSize;
        }

        private void RequirePage(uint index)
        {
            if (index >= offsets.Count) throw new ArgumentOutOfRangeException(nameof(index));
        }

        private static bool IsPositiveFinite(double value) => value > 0 && !double.IsInfinity(value);

        private sealed class PageOffsets
        {
            private readonly Dictionary<uint, double> heights = new Dictionary<uint, double>();
            private readonly Dictionary<uint, double> tree = new Dictionary<uint, double>();
            private double estimate;
            private uint firstSearchStep;

            public uint Count { get; private set; }
            public double Extent => Count == 0 ? 0 : GetOffset(Count);

            public void Reset(uint count, double estimatedHeight)
            {
                Count = count;
                estimate = estimatedHeight;
                heights.Clear();
                tree.Clear();
                firstSearchStep = 1;
                while (firstSearchStep <= count / 2) firstSearchStep <<= 1;
            }

            public double GetHeight(uint index) => heights.TryGetValue(index, out double height) ? height : estimate;

            public bool SetHeight(uint index, double height)
            {
                double difference = height - GetHeight(index);
                if (difference == 0) return false;
                if (height == estimate)
                {
                    heights.Remove(index);
                }
                else
                {
                    heights[index] = height;
                }

                // Store only the differences from the estimated height in a sparse Fenwick tree.
                for (uint oneBased = index + 1; ;)
                {
                    var total = ReadNode(oneBased) + difference;
                    if (total == 0)
                    {
                        tree.Remove(oneBased);
                    }
                    else
                    {
                        tree[oneBased] = total;
                    }
                    uint stride = LowestSetBit(oneBased);
                    if (stride > Count - oneBased) break;
                    oneBased += stride;
                }
                return true;
            }

            public double GetOffset(uint index)
            {
                double adjustment = 0;
                for (uint node = index; node > 0; node -= LowestSetBit(node))
                {
                    adjustment += ReadNode(node);
                }
                return PageGap + index * (estimate + PageGap) + adjustment;
            }

            public uint GetPageAt(double offset)
            {
                if (Count <= 1 || !(offset >= PageGap)) return 0;
                uint index = 0;
                double adjustment = 0;
                for (uint step = firstSearchStep; step > 0; step >>= 1)
                {
                    if (step >= Count - index) continue;
                    uint candidate = index + step;
                    double candidateAdjustment = adjustment + ReadNode(candidate);
                    double boundary = PageGap / 2 + candidate * (estimate + PageGap) + candidateAdjustment;
                    if (boundary <= offset)
                    {
                        index = candidate;
                        adjustment = candidateAdjustment;
                    }
                }
                return index;
            }

            private double ReadNode(uint index) => tree.TryGetValue(index, out double value) ? value : 0;

            private static uint LowestSetBit(uint value) => value & unchecked(0u - value);
        }
    }
}
