using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace FocusNote.Views;

/// <summary>
/// 标签选择器（弹窗系统 2.0）：已选标签和输入框合成一个圆角标签盒，
/// 下方是「常用标签」胶囊，选中态带勾。首页卡片菜单和编辑页共用。
/// </summary>
internal static class TagPicker
{
    private static FontFamily IconFace =>
        ThemeService.Find("IconFont") as FontFamily ?? new FontFamily("Segoe Fluent Icons");

    public static async Task<List<string>?> ShowAsync(XamlRoot root, NoteEntry entry)
    {
        var selected = NoteLibrary.NormalizeTags(entry.Tags);
        var usage = NoteLibrary.Current.GetTagUsage();
        var allTags = usage.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var counts = usage.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Count), StringComparer.OrdinalIgnoreCase);

        var panel = new StackPanel { Width = 440, Spacing = 12 };

        // ---- 已选标签 + 输入框（合成一个标签盒） ----
        var labelRow = new Grid();
        labelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        labelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        labelRow.Children.Add(new TextBlock
        {
            Text = "已选标签",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeService.Brush("TextSecondary")
        });
        var countText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeService.Brush("TextTertiary")
        };
        Grid.SetColumn(countText, 1);
        labelRow.Children.Add(countText);

        var boxWrap = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        var input = new TextBox
        {
            PlaceholderText = "输入标签后回车…",
            FontSize = 13,
            Width = 150,
            MinHeight = 28,
            Height = 30,
            Padding = new Thickness(4, 0, 4, 0),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        AutomationProperties.SetName(input, "输入新标签");
        boxWrap.Children.Add(input);

        var tagBox = new Border
        {
            MinHeight = 46,
            Padding = new Thickness(8, 7, 8, 7),
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            Background = ThemeService.Brush("Surface"),
            BorderBrush = ThemeService.Brush("DialogInputBorder"),
            Child = boxWrap
        };
        input.GotFocus += (_, _) => tagBox.BorderBrush = ThemeService.Brush("Accent");
        input.LostFocus += (_, _) => tagBox.BorderBrush = ThemeService.Brush("DialogInputBorder");
        tagBox.Tapped += (_, _) => input.Focus(FocusState.Programmatic);

        panel.Children.Add(labelRow);
        panel.Children.Add(tagBox);
        panel.Children.Add(new TextBlock
        {
            Text = "从下方选择，或直接输入新标签后按回车。",
            FontSize = 11.5,
            Foreground = ThemeService.Brush("TextTertiary")
        });

        // ---- 常用标签 ----
        var suggestLabel = new TextBlock
        {
            Text = "常用标签",
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeService.Brush("TextSecondary"),
            Margin = new Thickness(0, 2, 0, 0)
        };
        var suggestWrap = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        panel.Children.Add(suggestLabel);
        panel.Children.Add(suggestWrap);

        var error = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ThemeService.Brush("DangerText"),
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap
        };
        panel.Children.Add(error);

        var noteRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        noteRow.Children.Add(new TextBlock
        {
            Text = "ⓘ",
            FontFamily = new FontFamily("Segoe UI Symbol"),
            FontSize = 14,
            Foreground = ThemeService.Brush("Accent"),
            VerticalAlignment = VerticalAlignment.Top
        });
        noteRow.Children.Add(new TextBlock
        {
            Text = "标签可以按科目、状态自由组合；在首页点击标签即可筛选。",
            FontSize = 12,
            Foreground = ThemeService.Brush("TextSecondary"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 382
        });
        panel.Children.Add(new Border
        {
            Padding = new Thickness(11, 10, 11, 10),
            CornerRadius = new CornerRadius(11),
            Background = ThemeService.Brush("AccentFaint"),
            Child = noteRow
        });

        void SetError(string message)
        {
            error.Text = message;
            error.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        Button Chip(string tag, bool selectedChip)
        {
            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (selectedChip)
            {
                content.Children.Add(new FontIcon
                {
                    Glyph = "\uF28E",
                    FontFamily = IconFace,
                    FontSize = 11,
                    Foreground = ThemeService.Brush("AccentDeep"),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            content.Children.Add(new TextBlock
            {
                Text = "#" + tag,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (selectedChip)
            {
                content.Children.Add(new TextBlock
                {
                    Text = "×",
                    FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = 0.65
                });
            }

            return new Button
            {
                Content = content,
                Height = 30,
                MinHeight = 30,
                Padding = new Thickness(11, 0, 11, 0),
                CornerRadius = new CornerRadius(15),
                BorderThickness = new Thickness(selectedChip ? 0 : 1),
                BorderBrush = ThemeService.Brush("DialogBorder"),
                Background = ThemeService.Brush(selectedChip ? "AccentSoft" : "Surface"),
                Foreground = ThemeService.Brush(selectedChip ? "AccentDeep" : "TextSecondary"),
                UseSystemFocusVisuals = false
            };
        }

        void RefreshChips()
        {
            countText.Text = $"{selected.Count} / {NoteLibrary.MaxTagsPerNote}";

            // 标签盒里保留输入框，只重建前面的已选标签
            for (var i = boxWrap.Children.Count - 1; i >= 0; i--)
                if (!ReferenceEquals(boxWrap.Children[i], input)) boxWrap.Children.RemoveAt(i);

            var insertAt = 0;
            foreach (var tag in selected.ToList())
            {
                var chip = Chip(tag, selectedChip: true);
                var name = tag;
                chip.Click += (_, _) =>
                {
                    selected.RemoveAll(t => string.Equals(t, name, StringComparison.OrdinalIgnoreCase));
                    SetError("");
                    RefreshChips();
                    input.Focus(FocusState.Programmatic);
                };
                AutomationProperties.SetName(chip, "移除标签 " + tag);
                ToolTipService.SetToolTip(chip, "点击移除这个标签");
                boxWrap.Children.Insert(insertAt++, chip);
            }

            suggestWrap.Children.Clear();
            if (allTags.Count == 0)
            {
                suggestWrap.Children.Add(new TextBlock
                {
                    Text = "暂无已有标签，直接在上面输入新标签即可。",
                    FontSize = 12,
                    Foreground = ThemeService.Brush("TextTertiary"),
                    Margin = new Thickness(2, 4, 0, 4)
                });
                return;
            }

            foreach (var tag in allTags)
            {
                var on = selected.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
                var chip = Chip(tag, selectedChip: on);
                var name = tag;
                chip.Click += (_, _) =>
                {
                    if (selected.Any(t => string.Equals(t, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        selected.RemoveAll(t => string.Equals(t, name, StringComparison.OrdinalIgnoreCase));
                        SetError("");
                    }
                    else
                    {
                        AddTag(name);
                        return;
                    }
                    RefreshChips();
                    input.Focus(FocusState.Programmatic);
                };
                AutomationProperties.SetName(chip, (on ? "移除标签 " : "选择标签 ") + tag);
                var count = counts.TryGetValue(tag, out var c) ? c : 1;
                ToolTipService.SetToolTip(chip, $"{count} 本笔记使用");
                suggestWrap.Children.Add(chip);
            }
        }

        void AddTag(string? raw)
        {
            var tag = NoteLibrary.NormalizeTag(raw);
            if (tag.Length == 0) return;

            if (selected.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)))
            {
                SetError("这个标签已经选过了。");
                input.Text = "";
                input.Focus(FocusState.Programmatic);
                return;
            }
            if (selected.Count >= NoteLibrary.MaxTagsPerNote)
            {
                SetError($"最多只能选 {NoteLibrary.MaxTagsPerNote} 个标签，先移除一个再添加。");
                return;
            }

            selected.Add(tag);
            if (!allTags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)))
                allTags.Add(tag);
            SetError("");
            RefreshChips();
            input.Focus(FocusState.Programmatic);
        }

        void AddFromInput()
        {
            var text = input.Text;
            if (string.IsNullOrWhiteSpace(text)) return;
            if (NoteLibrary.NormalizeTag(text).Length == 0) return;
            AddTag(text);
            if (selected.Any(t => string.Equals(t, NoteLibrary.NormalizeTag(text), StringComparison.OrdinalIgnoreCase)))
                input.Text = "";
        }

        input.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            AddFromInput();
        };
        input.TextChanged += (_, _) =>
        {
            if (input.Text.Length == 0) SetError("");
        };

        RefreshChips();

        var dialog = new FocusDialog
        {
            Title = "标签",
            Subtitle = "给笔记加上便于筛选的标签",
            FooterHint = $"最多添加 {NoteLibrary.MaxTagsPerNote} 个标签",
            Content = panel,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.None,
            XamlRoot = root,
            RequestedTheme = ThemeService.IsDark ? ElementTheme.Dark : ElementTheme.Light
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary
            ? NoteLibrary.NormalizeTags(selected)
            : null;
    }
}
