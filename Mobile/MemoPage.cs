using Item = VRCX.Sync.Entry;
using VRCX.Sync;

namespace VRCX.Mobile;

internal sealed class MemoPage : ContentPage
{
    internal MemoPage(Item item, Edit? draft, Func<Edit, Task> save)
    {
        Title = item.Kind == "Friend" ? "Person" : item.Kind;
        BackgroundColor = Theme.Base;
        var conflict = draft != null && draft.Original != item.Memo;
        var editor = new Editor
        {
            Text = draft?.Text ?? item.Memo, TextColor = Theme.Ink, FontSize = 16,
            HeightRequest = 170, Placeholder = "Write a private memo…", PlaceholderColor = Theme.Muted,
            BackgroundColor = Colors.Transparent
        };
        var body = new VerticalStackLayout { Padding = 20, Spacing = 14 };
        body.Add(Theme.Text(item.Name, 27, bold: true));
        body.Add(Theme.Text(item.Id, 12, Theme.Muted));
        if (item.Groups.Length > 0) body.Add(Theme.Text("★  " + item.Groups, 15, Theme.Mint));
        if (item.Detail.Length > 0) body.Add(Theme.Card(Theme.Text(item.Detail)));
        if (conflict)
        {
            body.Add(Theme.Text("Changed on PC", 18, Theme.Amber, true));
            body.Add(Theme.Text(item.Memo.Length == 0 ? "(Removed on PC)" : item.Memo));
            body.Add(Theme.Text("Review both versions. Saving your text queues it for the next sync.", 14, Theme.Muted));
        }
        body.Add(Theme.Text(conflict ? "Your version" : "Local memo", 17, bold: true));
        body.Add(Theme.Card(editor, 10));
        body.Add(Theme.Text("Clear the text and save to remove this memo. Sync to apply changes on the PC.", 13, Theme.Muted));
        var submit = Theme.Action(conflict ? "Keep my version" : "Save on phone", true);
        var discard = Theme.Action(conflict ? "Use PC version" : "Discard pending change");
        body.Add(submit);
        if (draft != null) body.Add(discard);
        Content = new ScrollView { Content = body };

        async Task Commit(string text)
        {
            if (text != item.Memo && (text.Length > Protocol.MaxMemo || item.Memo.Length > Protocol.MaxMemo))
            {
                await DisplayAlertAsync("Memo too long", "Edit memos over 4,096 characters on the PC.", "OK");
                return;
            }
            submit.IsEnabled = discard.IsEnabled = false;
            try
            {
                await save(new(item.Kind, item.Id, item.Memo, text));
                await Navigation.PopAsync();
            }
            catch (Exception ex)
            {
                await DisplayAlertAsync("Could not save", ex is InvalidOperationException
                    ? "Sync the 50 queued changes before adding another." : "Check the phone’s secure storage.", "OK");
            }
            finally { submit.IsEnabled = discard.IsEnabled = true; }
        }

        submit.Clicked += async (_, _) => await Commit(editor.Text ?? "");
        discard.Clicked += async (_, _) => await Commit(item.Memo);
    }
}
