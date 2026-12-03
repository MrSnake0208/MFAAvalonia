using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using MFAAvalonia.Extensions;
using MFAAvalonia.Helper;
using Newtonsoft.Json;
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace MFAAvalonia.YuanHub;

public sealed class YuanHubAccountSettings : UserControl
{
    public const string TitleKey = "YuanHubAccounts";

    private readonly StackPanel _rows = new() { Spacing = 8 };

    public YuanHubAccountSettings()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 8), Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = "YuanHubSettingsHint".ToLocalization(),
            TextWrapping = TextWrapping.Wrap
        });
        var add = new Button { Content = "YuanHubAdd".ToLocalization() };
        add.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window owner) await YuanHubAccountControls.AddAsync(owner);
        };
        panel.Children.Add(add);
        panel.Children.Add(_rows);
        Content = panel;
        AttachedToVisualTree += (_, _) =>
        {
            YuanHubAccounts.Changed += Refresh;
            Refresh();
        };
        DetachedFromVisualTree += (_, _) => YuanHubAccounts.Changed -= Refresh;
    }

    private void Refresh()
    {
        _rows.Children.Clear();
        foreach (var account in YuanHubAccounts.Items)
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 12,
                Margin = new Thickness(0, 4)
            };
            var label = new StackPanel { Spacing = 3 };
            label.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(account.Note) || account.Pending ? account.ChoiceLabel : account.DisplayName,
                TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeight.SemiBold
            });
            if (!string.IsNullOrEmpty(account.Note))
                label.Children.Add(Secondary(account.Pending ? account.Note
                    : string.Format("YuanHubWebsiteLine".ToLocalization(), account.Name, account.Tail)));
            label.Children.Add(Secondary(account.Verification switch
            {
                YuanHubVerification.Valid => "YuanHubValid".ToLocalization(),
                YuanHubVerification.Invalid => "YuanHubInvalid".ToLocalization(),
                _ => "YuanHubUnverified".ToLocalization()
            }));
            var edit = new Button { Content = "YuanHubEditNote".ToLocalization() };
            var delete = new Button { Content = LangKeys.Delete.ToLocalization() };
            AutomationProperties.SetName(edit, $"{edit.Content}：{account.ChoiceLabel}");
            AutomationProperties.SetName(delete, $"{delete.Content}：{account.ChoiceLabel}");
            edit.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is Window owner)
                    await YuanHubAccountControls.EditNoteAsync(owner, account.Reference);
            };
            delete.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is Window owner)
                    await YuanHubAccountControls.DeleteAsync(owner, account.Reference);
            };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { edit, delete } };
            Grid.SetColumn(actions, 1);
            row.Children.Add(label);
            row.Children.Add(actions);
            _rows.Children.Add(row);
        }
        if (_rows.Children.Count == 0)
            _rows.Children.Add(Secondary("YuanHubEmpty".ToLocalization()));
    }

    private static TextBlock Secondary(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        block.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("SukiLowText"));
        return block;
    }
}

internal static class YuanHubAccountControls
{
    internal static ComboBox CreateSelector(string label, Func<string?> read, Action<string> save,
        Func<bool> canEdit, Func<string?>? instanceReference = null)
    {
        const string add = "+";
        var box = new ComboBox { MinWidth = 220, MaxWidth = 440, MaxDropDownHeight = 320 };
        AutomationProperties.SetName(box, label);
        var refreshing = false;
        var adding = false;

        void Refresh()
        {
            refreshing = true;
            var current = YuanHubAccounts.Canonical(read());
            var choices = YuanHubAccounts.Items.Select(account =>
                new ComboBoxItem { Content = account.ChoiceLabel, Tag = account.Reference }).ToList();
            if (instanceReference != null)
                choices.Insert(0, new ComboBoxItem
                {
                    Content = string.Format("YuanHubFollowInstance".ToLocalization(), YuanHubAccounts.Label(instanceReference())),
                    Tag = ""
                });
            else
            {
                choices.Add(new() { Content = "YuanHubDoNotSync".ToLocalization(), Tag = YuanHubAccounts.None });
                if (current.Length == 0)
                    choices.Insert(0, new() { Content = "YuanHubUnselected".ToLocalization(), Tag = "", IsEnabled = false });
            }

            if (!choices.Any(option => Equals(option.Tag, current)))
                choices.Insert(0, new() { Content = "YuanHubDeleted".ToLocalization(), Tag = current, IsEnabled = false });
            choices.Add(new() { Content = "YuanHubAddChoice".ToLocalization(), Tag = add });
            box.ItemsSource = choices;
            box.SelectedItem = choices.First(option => Equals(option.Tag, current));
            refreshing = false;
        }

        void RefreshAfterSelection() => Dispatcher.UIThread.Post(Refresh);

        box.SelectionChanged += async (_, _) =>
        {
            if (refreshing || adding || box.SelectedItem is not ComboBoxItem { Tag: string selected }) return;
            if (!canEdit()) { Refresh(); return; }
            if (selected == add)
            {
                Refresh();
                if (TopLevel.GetTopLevel(box) is not Window owner) return;
                adding = true;
                try
                {
                    var reference = await AddAsync(owner);
                    if (reference != null && TopLevel.GetTopLevel(box) != null && canEdit())
                        save(reference);
                }
                finally
                {
                    adding = false;
                    Refresh();
                }
                return;
            }
            save(selected);
        };
        box.AttachedToVisualTree += (_, _) =>
        {
            YuanHubAccounts.Changed += RefreshAfterSelection;
            YuanHubAccounts.SelectionChanged += RefreshAfterSelection;
            Refresh();
        };
        box.DetachedFromVisualTree += (_, _) =>
        {
            YuanHubAccounts.Changed -= RefreshAfterSelection;
            YuanHubAccounts.SelectionChanged -= RefreshAfterSelection;
        };
        Refresh();
        return box;
    }

    internal static Task<string?> AddAsync(Window owner)
    {
        var token = new TextBox { PasswordChar = '●' };
        var note = new TextBox { MaxLength = 20 };
        var error = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var submit = new Button { Content = "YuanHubVerifyAndSave".ToLocalization(), IsDefault = true };
        var form = new StackPanel
        {
            Spacing = 10,
            Children = { Field("YuanHubCode", token), Field("YuanHubOptionalNote", note), error }
        };
        var window = Dialog("YuanHubAdd", form, submit);
        window.Opened += (_, _) => token.Focus();
        submit.Click += async (_, _) =>
        {
            var code = YuanHubAccounts.NormalizeCode(token.Text);
            if (code.Length == 0) { Message(error, "YuanHubInvalidCode"); return; }
            submit.IsEnabled = false;
            token.IsReadOnly = note.IsReadOnly = true;
            Message(error, "YuanHubChecking");
            try
            {
                var check = await YuanHubAccounts.VerifyAsync(code);
                if (!window.IsVisible) return;
                if (check.Status != YuanHubVerification.Valid)
                {
                    Message(error, check.Status == YuanHubVerification.Invalid ? "YuanHubInvalidCode" : "YuanHubNetworkError");
                    return;
                }
                if (YuanHubAccounts.Find(YuanHubAccounts.Prefix + check.Id) is { } existing
                    && !await ConfirmAsync(window, "YuanHubReplace", new TextBlock
                    {
                        Text = string.Format("YuanHubReplaceQuestion".ToLocalization(), existing.DisplayName),
                        TextWrapping = TextWrapping.Wrap
                    }, confirmDefault: true))
                {
                    error.IsVisible = false;
                    return;
                }
                window.Close(YuanHubAccounts.SaveVerified(check, code, note.Text?.Trim() ?? ""));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                Message(error, "YuanHubStorageError");
            }
            finally
            {
                submit.IsEnabled = true;
                token.IsReadOnly = note.IsReadOnly = false;
            }
        };
        return window.ShowDialog<string?>(owner);
    }

    internal static Task EditNoteAsync(Window owner, string reference)
    {
        if (YuanHubAccounts.Find(reference) is not { } account) return Task.CompletedTask;
        var note = new TextBox { MaxLength = 20, Text = account.Note };
        var error = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var submit = new Button { Content = "YuanHubSaveNote".ToLocalization(), IsDefault = true };
        var form = new StackPanel { Spacing = 8, Children = { Field("YuanHubOptionalNote", note), error } };
        var window = Dialog("YuanHubEditNote", form, submit);
        window.Opened += (_, _) => note.Focus();
        submit.Click += (_, _) =>
        {
            try
            {
                YuanHubAccounts.SaveNote(reference, note.Text?.Trim() ?? "");
                window.Close();
            }
            catch (IOException) { Message(error, "YuanHubStorageError"); }
        };
        return window.ShowDialog(owner);
    }

    internal static async Task DeleteAsync(Window owner, string reference)
    {
        if (YuanHubAccounts.Find(reference) is not { } account) return;
        try
        {
            var references = YuanHubAccountMigration.References(account.Reference);
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock
            {
                Text = string.Format("YuanHubDeleteQuestion".ToLocalization(), account.ChoiceLabel),
                TextWrapping = TextWrapping.Wrap
            });
            if (references.Count > 0)
            {
                panel.Children.Add(new TextBlock { Text = "YuanHubReferencedBy".ToLocalization() });
                panel.Children.Add(new ScrollViewer
                {
                    MaxHeight = 240,
                    Content = new TextBlock { Text = string.Join("\n", references), TextWrapping = TextWrapping.Wrap }
                });
            }
            if (await ConfirmAsync(owner, "YuanHubDelete", panel, confirmDefault: false)
                && !YuanHubAccounts.Delete(reference))
                ToastHelper.Warn("YuanHubDeleteInUse".ToLocalization());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ToastHelper.Warn("YuanHubStorageError".ToLocalization());
        }
    }

    private static Task<bool> ConfirmAsync(Window owner, string action, Control content, bool confirmDefault)
    {
        var submit = new Button { Content = action.ToLocalization(), IsDefault = confirmDefault };
        var dialog = Dialog(action, content, submit);
        submit.Click += (_, _) => dialog.Close(true);
        return dialog.ShowDialog<bool>(owner);
    }

    private static Window Dialog(string title, Control content, Button submit)
    {
        var cancel = new Button { Content = LangKeys.ButtonCancel.ToLocalization(), IsCancel = true };
        var buttons = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right, Orientation = Orientation.Horizontal,
            Spacing = 8, Children = { cancel, submit }
        };
        var window = new Window
        {
            Title = title.ToLocalization(), Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(20), Spacing = 16, Children = { content, buttons } }
        };
        window.Opened += (_, _) => (submit.IsDefault ? submit : cancel).Focus();
        cancel.Click += (_, _) => window.Close();
        return window;
    }

    private static Control Field(string key, TextBox editor)
    {
        var label = key.ToLocalization();
        AutomationProperties.SetName(editor, label);
        return new StackPanel { Spacing = 4, Children = { new TextBlock { Text = label }, editor } };
    }

    private static void Message(TextBlock target, string key)
    {
        target.Text = key.ToLocalization();
        target.IsVisible = true;
    }
}
