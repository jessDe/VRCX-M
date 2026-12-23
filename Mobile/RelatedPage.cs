using VRCX.Mobile.VRChat;

namespace VRCX.Mobile;

internal sealed class RelatedPage : ContentPage
{
    private readonly VerticalStackLayout body = new() { Padding = 18, Spacing = 10 };
    private readonly Button more = Theme.Action("Load more");
    private readonly Label info = Theme.Text("", 14, Theme.Muted);
    private int offset;

    internal RelatedPage(Api api, Section page, Func<Row, Task> show, Func<Task> expired)
    {
        Title = page.Label;
        BackgroundColor = Theme.Base;
        body.Add(info);
        body.Add(more);
        Content = new ScrollView { Content = body };
        async Task Load()
        {
            more.IsEnabled = false;
            info.Text = "Loading…";
            try
            {
                var items = page.Parse(await api.Send(page.Query("", offset)));
                foreach (var row in items)
                {
                    var button = Theme.Action(Fields.Join(row.Title, row.Detail));
                    button.LineBreakMode = LineBreakMode.TailTruncation;
                    button.Clicked += async (_, _) => await show(row);
                    body.Insert(body.Count - 1, button);
                }
                offset += items.Count;
                info.Text = offset == 0 ? "Nothing here yet." : $"{offset} shown";
                more.IsVisible = page.Paged && items.Count >= Section.Size;
            }
            catch (ApiError ex) when (ex.Status == 401) { await expired(); }
            catch (Exception ex) { info.Text = MainPage.Explain(ex); }
            finally { more.IsEnabled = true; }
        }
        more.Clicked += async (_, _) => await Load();
        Loaded += async (_, _) => { if (offset == 0) await Load(); };
    }
}
