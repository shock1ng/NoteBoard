using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Markdig;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.Foundation;

namespace JohnnyboardPdf
{
    public sealed partial class NotebookEditor : UserControl
    {
        private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
            .DisableHtml()
            .UseTaskLists()
            .Build();
        private static readonly FontFamily CodeFont = new FontFamily("Consolas");
        private static readonly Regex LineEndings = new Regex("\r\n|\r|\n");
        private string markdown = "";
        private string editorText = "";
        private bool loadingSource;
        private bool showingPreview;
        private int previewVersion;
        private bool loadingCanvas;
        private TextBox activeTextBox;

        public NotebookEditor()
        {
            InitializeComponent();
        }

        internal event EventHandler Changed;

        internal string Markdown
        {
            get => markdown;
            set
            {
                value = value ?? "";
                if (value == markdown)
                    return;

                markdown = value;
                loadingSource = true;
                loadingCanvas = true;
                try
                {
                    SourceBox.Text = value;
                    editorText = SourceBox.Text;
                    foreach (var child in PageSurface.Children)
                    {
                        if (child is TextBox box)
                            box.TextChanged -= DirectTextChanged;
                    }
                    for (int index = PageSurface.Children.Count - 1; index >= 0; index--)
                    {
                        if (PageSurface.Children[index] is TextBox)
                            PageSurface.Children.RemoveAt(index);
                    }
                    activeTextBox = null;
                    if (!string.IsNullOrWhiteSpace(value))
                        CreateTextBox(value, 32, 30, false);
                }
                finally
                {
                    loadingCanvas = false;
                    loadingSource = false;
                }
                if (showingPreview)
                    RefreshPreview();
            }
        }

        private void Source_TextChanged(object sender, TextChangedEventArgs args)
        {
            if (loadingSource || !(sender is TextBox source) || source.Text == editorText)
                return;

            editorText = source.Text;
            markdown = editorText;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private void PageSurface_DoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
        {
            if (showingPreview)
                return;
            Point point = args.GetPosition(PageSurface);
            CreateTextBox(string.Empty, Math.Max(24, point.X - 8), Math.Max(20, point.Y - 18), true);
            args.Handled = true;
        }

        private void CreateTextBox(string text, double left, double top, bool focus)
        {
            var box = new TextBox
            {
                Text = text ?? string.Empty,
                Width = 620,
                MinHeight = 48,
                MaxHeight = 500,
                Padding = new Thickness(10, 7, 10, 7),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 194, 207, 225)),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255)),
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 26, 39, 58)),
                FontSize = 17,
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true,
                IsSpellCheckEnabled = false,
                IsTextPredictionEnabled = false
            };
            box.TextChanged += DirectTextChanged;
            box.LostFocus += DirectTextLostFocus;
            PageSurface.Children.Add(box);
            Canvas.SetLeft(box, left);
            Canvas.SetTop(box, top);
            activeTextBox = box;
            if (focus)
            {
                box.Focus(FocusState.Programmatic);
                box.Select(box.Text.Length, 0);
            }
        }

        private void DirectTextChanged(object sender, TextChangedEventArgs args)
        {
            if (loadingCanvas || !(sender is TextBox))
                return;
            RebuildMarkdown();
        }

        private void DirectTextLostFocus(object sender, RoutedEventArgs args)
        {
            RebuildMarkdown();
        }

        private void RebuildMarkdown()
        {
            if (loadingCanvas)
                return;
            var parts = new System.Collections.Generic.List<string>();
            foreach (var child in PageSurface.Children)
            {
                if (child is TextBox box && !string.IsNullOrWhiteSpace(box.Text))
                    parts.Add(box.Text.Trim());
            }
            string value = string.Join("\n\n", parts);
            loadingSource = true;
            try
            {
                SourceBox.Text = value;
                editorText = value;
                markdown = value;
            }
            finally
            {
                loadingSource = false;
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private TextBox EditingBox => activeTextBox;

        private void Edit_Click(object sender, RoutedEventArgs args) => SetPreview(false);

        private void Preview_Click(object sender, RoutedEventArgs args) => SetPreview(true);

        private void SetPreview(bool show)
        {
            EditMode.IsChecked = !show;
            PreviewMode.IsChecked = show;
            if (show == showingPreview)
                return;

            showingPreview = show;
            PageScroll.Visibility = FormatScroll.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            SourceBox.Visibility = Visibility.Collapsed;
            PreviewView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
                RefreshPreview();
            else
                previewVersion++;
        }

        private async void RefreshPreview()
        {
            int version = ++previewVersion;
            string source = markdown;
            PreviewContent.Children.Clear();
            try
            {
                var document = await Task.Run(() => Markdig.Markdown.Parse(source, Pipeline));
                if (version != previewVersion)
                    return;

                RenderBlocks(document, PreviewContent);
            }
            catch (Exception)
            {
                if (version != previewVersion)
                    return;

                PreviewContent.Children.Clear();
                PreviewContent.Children.Add(new TextBlock { Text = source, TextWrapping = TextWrapping.Wrap });
            }
        }

        private void Inline_Click(object sender, RoutedEventArgs args)
        {
            if (sender is Button button && button.Tag is string marker)
                WrapSelection(marker, marker);
        }

        private void Code_Click(object sender, RoutedEventArgs args)
        {
            var box = EditingBox;
            if (box == null)
                return;
            string text = box.SelectedText;
            int fenceLength = 1;
            foreach (Match match in Regex.Matches(text, "`+"))
                fenceLength = Math.Max(fenceLength, match.Length + 1);

            bool multiline = LineEndings.IsMatch(text);
            string fence = new string('`', multiline ? Math.Max(3, fenceLength) : fenceLength);
            if (!multiline)
            {
                bool pad = text.StartsWith("`", StringComparison.Ordinal) || text.EndsWith("`", StringComparison.Ordinal);
                WrapSelection(pad ? fence + " " : fence, pad ? " " + fence : fence);
                return;
            }
            WrapSelection("\n" + fence + "\n", "\n" + fence + "\n");
        }

        private void Link_Click(object sender, RoutedEventArgs args)
        {
            var box = EditingBox;
            if (box == null)
                return;
            int start = box.SelectionStart;
            string label = box.SelectedText;
            if (label.Length == 0)
                label = "链接文字";
            const string address = "https://";
            string text = "[" + label + "](" + address + ")";
            box.SelectedText = text;
            box.Focus(FocusState.Programmatic);
            box.Select(start + label.Length + 3, address.Length);
        }

        private void WrapSelection(string before, string after)
        {
            var box = EditingBox;
            if (box == null)
                return;
            int start = box.SelectionStart;
            string selected = box.SelectedText;
            box.SelectedText = before + selected + after;
            box.Focus(FocusState.Programmatic);
            box.Select(start + before.Length, selected.Length);
        }

        private void Prefix_Click(object sender, RoutedEventArgs args)
        {
            if (!(sender is FrameworkElement button) || !(button.Tag is string prefix))
                return;

            var box = EditingBox;
            if (box == null)
                return;
            string text = box.Text;
            int start = box.SelectionStart;
            int end = start + box.SelectionLength;
            int lineStart = start;
            while (lineStart > 0 && text[lineStart - 1] != '\r' && text[lineStart - 1] != '\n')
                lineStart--;

            string original = text.Substring(lineStart, end - lineStart);
            string replacement = prefix + LineEndings.Replace(original, match =>
                match.Index + match.Length == original.Length ? match.Value : match.Value + prefix);
            box.Select(lineStart, original.Length);
            box.SelectedText = replacement;
            box.Focus(FocusState.Programmatic);
            box.Select(lineStart + replacement.Length, 0);
        }

        private void RenderBlocks(ContainerBlock blocks, Panel target)
        {
            foreach (var block in blocks)
            {
                switch (block)
                {
                    case HeadingBlock heading:
                        var title = MakeText(heading.Inline);
                        title.FontSize = Math.Max(16, 30 - heading.Level * 3);
                        title.FontWeight = FontWeights.SemiBold;
                        title.Margin = new Thickness(0, 5, 0, 1);
                        target.Children.Add(title);
                        break;
                    case ParagraphBlock paragraph:
                        target.Children.Add(MakeText(paragraph.Inline));
                        break;
                    case CodeBlock code:
                        var snippet = new TextBlock
                        {
                            Text = code.Lines.ToString(),
                            FontFamily = CodeFont,
                            FontSize = 14,
                            TextWrapping = TextWrapping.Wrap,
                            IsTextSelectionEnabled = true
                        };
                        target.Children.Add(new Border { Style = (Style)Resources["PreviewCodeStyle"], Child = snippet });
                        break;
                    case ListBlock list:
                        RenderList(list, target);
                        break;
                    case QuoteBlock quote:
                        var quoteContent = new StackPanel { Spacing = 6 };
                        RenderBlocks(quote, quoteContent);
                        target.Children.Add(new Border { Style = (Style)Resources["PreviewQuoteStyle"], Child = quoteContent });
                        break;
                    case ThematicBreakBlock _:
                        target.Children.Add(new Border { Style = (Style)Resources["PreviewRuleStyle"] });
                        break;
                    case ContainerBlock nested:
                        RenderBlocks(nested, target);
                        break;
                }
            }
        }

        private void RenderList(ListBlock list, Panel target)
        {
            var rows = new StackPanel { Spacing = 5 };
            if (!int.TryParse(Convert.ToString(list.OrderedStart, CultureInfo.InvariantCulture), NumberStyles.None,
                CultureInfo.InvariantCulture, out int index))
            {
                index = 1;
            }
            foreach (var block in list)
            {
                if (!(block is ListItemBlock item))
                    continue;

                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(new TextBlock
                {
                    Text = list.IsOrdered ? (index++).ToString(CultureInfo.CurrentCulture) + "." : "•",
                    MinWidth = 12,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    FontSize = 15
                });
                var content = new StackPanel { Spacing = 5 };
                RenderBlocks(item, content);
                Grid.SetColumn(content, 1);
                row.Children.Add(content);
                rows.Children.Add(row);
            }
            target.Children.Add(rows);
        }

        private static TextBlock MakeText(ContainerInline contents)
        {
            var text = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                FontSize = 15,
            };
            AppendInlines(contents, text.Inlines);
            return text;
        }

        private static void AppendInlines(ContainerInline source, InlineCollection target)
        {
            for (var inline = source?.FirstChild; inline != null; inline = inline.NextSibling)
            {
                switch (inline)
                {
                    case LiteralInline literal:
                        target.Add(new Run { Text = literal.Content.ToString() });
                        break;
                    case HtmlEntityInline entity:
                        target.Add(new Run { Text = entity.Transcoded.ToString() });
                        break;
                    case CodeInline code:
                        target.Add(new Run { Text = code.Content, FontFamily = CodeFont });
                        break;
                    case LineBreakInline line:
                        if (line.IsHard)
                            target.Add(new LineBreak());
                        else
                            target.Add(new Run { Text = " " });
                        break;
                    case EmphasisInline emphasis:
                        Span style = emphasis.DelimiterCount == 2 ? (Span)new Bold() : new Italic();
                        AppendInlines(emphasis, style.Inlines);
                        target.Add(style);
                        break;
                    case LinkInline link when link.IsImage:
                        target.Add(new Run { Text = "〔图片：" });
                        AppendInlines(link, target);
                        target.Add(new Run { Text = "〕" });
                        break;
                    case LinkInline link:
                        var label = new Underline();
                        AppendInlines(link, label.Inlines);
                        target.Add(label);
                        break;
                    case AutolinkInline autolink:
                        var address = new Underline();
                        address.Inlines.Add(new Run { Text = autolink.Url });
                        target.Add(address);
                        break;
                    case TaskList task:
                        target.Add(new Run { Text = task.Checked ? "☑ " : "☐ " });
                        break;
                    case ContainerInline nested:
                        AppendInlines(nested, target);
                        break;
                }
            }
        }
    }
}
