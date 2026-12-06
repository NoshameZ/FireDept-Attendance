using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FireDeptAttendance.Core;
using FireDeptAttendance.Services;

namespace FireDeptAttendance.Dialogs;

/// <summary>Save-time warning: "Save Anyway" (true) or "Go Back" (false).</summary>
public sealed class DuplicateWarningDialog : Window
{
    private bool _save;

    private DuplicateWarningDialog(Window? owner, List<Event> matches, Dictionary<long, long> counts)
    {
        Ui.SetupDialog(this, "Possible duplicate run", owner, 640, 340);
        SizeToContent = SizeToContent.Height;
        MaxHeight = DialogLayout.FitHeight(640);
        var (root, btns) = DialogLayout.Make();
        DialogLayout.Add(btns, Ui.Button("Go Back", Close, "AccentButton"), Dock.Right);
        DialogLayout.Add(btns, Ui.Button("Save Anyway", () => { _save = true; Close(); }, "GhostButton"), Dock.Right);

        var head = Ui.Text(matches.Count == 1
            ? "This run has the same location, call type and attendees as an existing run:"
            : $"This run has the same location, call type and attendees as {matches.Count} existing runs:", Lbl.Normal, true);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(Ui.M(head, 0, 0, 0, 8));
        var foot = Ui.Text("It may have been entered twice by accident. Choose \u201cGo Back\u201d to review your entries, " +
                           "or \u201cSave Anyway\u201d if this really is a separate run.", Lbl.Sub, true);
        DockPanel.SetDock(foot, Dock.Bottom);
        root.Children.Add(Ui.M(foot, 0, 8, 0, 0));

        var list = new ListBox { MaxHeight = 300 };
        foreach (var e in matches) list.Items.Add(DuplicateDetector.Describe(e, counts.GetValueOrDefault(e.Id)));
        root.Children.Add(list);
        Content = root;
    }

    public static bool Ask(Window? owner, List<Event> matches, Dictionary<long, long> counts)
    {
        var d = new DuplicateWarningDialog(owner, matches, counts);
        d.ShowDialog();
        return d._save;
    }
}

/// <summary>
/// Manual scan of all runs for duplicate groups. Nothing is deleted automatically; the user can
/// open any listed run in the normal edit dialog (where it can be changed or deleted).
/// </summary>
public sealed class DuplicatesDialog : Window
{
    private sealed record Item(string Text, Event? Ev, bool Header);

    private readonly ListBox _list = new();
    private readonly TextBlock _summary = Ui.Text("", Lbl.Normal, true);
    public bool Changed { get; private set; }

    public DuplicatesDialog(Window? owner)
    {
        Ui.SetupDialog(this, "Check for Duplicates", owner, DialogLayout.FitWidth(760), DialogLayout.FitHeight(560));
        var (root, btns) = DialogLayout.Make();
        DialogLayout.Add(btns, Ui.Button("Close", Close, "GhostButton"), Dock.Right);
        DialogLayout.Add(btns, Ui.Button("✎ Edit / Delete Selected…", EditSelected, "AccentButton"), Dock.Left);
        DialogLayout.Add(btns, Ui.Button("↻ Rescan", Scan, "GhostButton"), Dock.Left);

        DockPanel.SetDock(_summary, Dock.Top);
        root.Children.Add(Ui.M(_summary, 0, 0, 0, 4));
        var hint = Ui.Text("Runs match when location, call type and the attending members are all the same (date is not compared). " +
                           "Double-click a run to edit or delete it. Nothing is removed automatically.", Lbl.Sub, true);
        DockPanel.SetDock(hint, Dock.Top);
        root.Children.Add(Ui.M(hint, 0, 0, 0, 8));

        _list.DisplayMemberPath = nameof(Item.Text);
        _list.MouseDoubleClick += (_, e) => { if (_list.SelectedItem is Item { Ev: not null }) EditSelected(); };
        _list.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; EditSelected(); } };
        root.Children.Add(_list);
        Content = root;
        Scan();
    }

    private void Scan()
    {
        var db = App.Db;
        var groups = DuplicateDetector.FindAllGroups(db);
        var counts = db.AttendeeCountsByEvent();
        var items = new List<Item>();
        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            items.Add(new Item($"Group {i + 1} — {g.Count} matching runs", null, true));
            foreach (var e in g) items.Add(new Item("      " + DuplicateDetector.Describe(e, counts.GetValueOrDefault(e.Id)), e, false));
        }
        _list.ItemsSource = items;
        _summary.Text = groups.Count == 0
            ? "No duplicate runs found."
            : $"Found {groups.Count} group{(groups.Count == 1 ? "" : "s")} of possible duplicate runs " +
              $"({groups.Sum(g => g.Count)} runs).";
    }

    private void EditSelected()
    {
        if (_list.SelectedItem is not Item { Ev: { } sel })
        {
            Ui.Info("Check for Duplicates", "Select one of the listed runs first.");
            return;
        }
        var ev = App.Db.GetEvent(sel.Id);
        if (ev == null) { Scan(); return; }
        var dlg = new EventDialog(this, ev);
        dlg.ShowDialog();
        if (dlg.Deleted || dlg.SavedId != null) { Changed = true; Scan(); }
    }
}
