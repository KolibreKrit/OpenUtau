using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.Embedding {
    /// <summary>
    /// The bar above the embedded piano roll, which has no main window and so no track headers. Each track that
    /// sings has a tab naming its singer, in OpenUtau's warning colour while it has none, and the shown track's tab is
    /// underlined. Clicking the tab shows the track, and the arrow beside it opens the track header's singer menu, with
    /// the phonemizer and renderer under Advanced. Each choice is one step OpenUtau's undo takes back.
    /// </summary>
    public class TrackBar : UserControl, ICmdSubscriber {
        readonly Action<int> showTrack;
        readonly StackPanel tabs = new() { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(4, 2) };
        // The part the piano roll shows, whose track's tab is the shown one.
        Guid? shownPart;
        readonly Button addSinger = new() { Content = "Add singer…", Focusable = false, Margin = new Thickness(4, 0) };
        readonly Dictionary<int, Control> menuAnchors = new();

        /// <param name="showTrack">Shows the track of the given number in the piano roll.</param>
        public TrackBar(Action<int> showTrack) {
            this.showTrack = showTrack;
            // As the track header has it, so the singer grid isn't cut to a flyout's usual size.
            Styles.Add(new Style(x => x.OfType<FlyoutPresenter>().Class("singerFlyout")) {
                Setters = {
                    new Setter(MaxWidthProperty, 10000.0),
                    new Setter(MaxHeightProperty, 10000.0),
                    new Setter(PaddingProperty, new Thickness(5)),
                },
            });
            addSinger.Click += (_, _) => ShowAddSingerMenu();
            Content = new ScrollViewer {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = tabs,
            };
            DocManager.Inst.AddSubscriber(this);
            Refresh();
        }

        /// <summary>The tabs, in the project's track order.</summary>
        public IReadOnlyList<TrackTab> Tabs { get; private set; } = Array.Empty<TrackTab>();

        public bool ShowSingerMenu(int trackNo) {
            var tab = Tabs.FirstOrDefault(tab => tab.TrackNo == trackNo);
            if (tab == null || !menuAnchors.TryGetValue(trackNo, out var anchor)) return false;
            ShowMenu(tab, anchor);
            return true;
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            switch (cmd) {
                case LoadPartNotification load:
                    shownPart = load.PartId;
                    break;
                case LoadProjectNotification:
                    shownPart = null;
                    break;
                case TrackCommand or PartCommand or SingersRefreshedNotification:
                    break;
                case ValidateProjectNotification:
                    // An edit without a command of its own, or its Undo. Most change no tab, and leave an open menu be.
                    Dispatcher.UIThread.Post(() => {
                        if (!Shown().SequenceEqual(Tabs)) Refresh();
                    });
                    return;
                default:
                    return;
            }
            // Rebuilding can close a menu and remove its subscriber while DocManager publishes the command.
            Dispatcher.UIThread.Post(Refresh);
        }

        TrackTab[] Shown() {
            var project = DocManager.Inst.ProjectDoc;
            var part = shownPart is Guid id && project.TryGetPart(id, out var found) ? found : null;
            return project.Tracks
                .Where(track => Sings(project, track))
                .Select(track => new TrackTab(track, part?.TrackNo == track.TrackNo))
                .ToArray();
        }

        void Refresh() {
            Tabs = Shown();
            menuAnchors.Clear();
            tabs.Children.Clear();
            foreach (var tab in Tabs) {
                tabs.Children.Add(View(tab));
            }
            addSinger.IsEnabled = DocManager.Inst.ProjectDoc.Tracks.Length < 16;
            ToolTip.SetTip(addSinger, addSinger.IsEnabled ? "Add an empty singer" : "All 16 output pairs are in use");
            tabs.Children.Add(addSinger);
        }

        // A track holding only audio has no notes to show, and its singer sings nothing.
        static bool Sings(ProjectDoc project, TrackDoc track) {
            var parts = project.Parts.Where(part => part.TrackNo == track.TrackNo).ToList();
            return parts.Count == 0 || parts.Any(part => part is VoicePartDoc);
        }

        Control View(TrackTab tab) {
            // The buttons don't take the keyboard from the piano roll.
            var name = new Button {
                Content = tab.Text,
                Background = Brushes.Transparent,
                Focusable = false,
                Padding = new Thickness(8, 3, 4, 3),
            };
            name.Click += (_, args) => {
                args.Handled = true;
                showTrack(tab.TrackNo);
                if (!tab.HasSinger) ShowMenu(tab, name);
            };
            var menu = new Button {
                Content = "▾",
                Background = Brushes.Transparent,
                Focusable = false,
                Padding = new Thickness(4, 3, 8, 3),
            };
            menuAnchors[tab.TrackNo] = menu;
            ToolTip.SetTip(menu, "Choose the singer");
            menu.Click += (_, args) => {
                args.Handled = true;
                ShowMenu(tab, menu);
            };
            var view = new Border {
                BorderBrush = tab.Shown ? ThemeManager.AccentBrush1 : Brushes.Transparent,
                BorderThickness = new Thickness(0, 0, 0, 2),
                CornerRadius = new CornerRadius(4),
                Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { name, menu } },
            };
            if (tab.HasSinger) {
                view.Background = ThemeManager.NeutralAccentBrushSemi;
            } else {
                view.Bind(Border.BackgroundProperty, view.GetResourceObservable("WarningBrush"));
            }
            return view;
        }

        public void ShowAddSingerMenu() {
            ShowPicker(new SingerFlyoutViewModel(() => null, ReactiveCommand.Create<USinger>(AddSinger)), addSinger);
        }

        void AddSinger(USinger singer) {
            var project = DocManager.Inst.ProjectDoc;
            if (!singer.Found || project.Tracks.Length >= 16) return;
            var name = singer.LocalizedName;
            var named = name;
            for (int number = 2; project.Tracks.Any(track => track.TrackName == named); ++number) named = $"{name} {number}";
            var track = TrackDoc.CreateDefault(project, project.Tracks.Length, named);
            track = track with {
                SingerId = singer.Id,
                PhonemizerName = SingerManager.PhonemizerFor(singer)?.Id ?? track.PhonemizerName,
                RendererSettings = new RenderSettingsDoc(Core.Render.Renderers.GetDefaultRenderer(singer.SingerType), null, null),
            };
            var meter = project.TimeAxis.TimeSignatures[0];
            var part = new VoicePartDoc(Guid.NewGuid(), named, string.Empty, track.TrackNo, 0,
                project.Resolution * meter.BeatPerBar * 16 / meter.BeatUnit,
                ImmutableArray<NoteDoc>.Empty, ImmutableArray<CurveDoc>.Empty, ImmutableArray<MaskedCurveDoc>.Empty);
            DocManager.Inst.StartUndoGroup("command.track.add");
            try {
                DocManager.Inst.ExecuteCmd(new AddTrackCommand(track));
                DocManager.Inst.ExecuteCmd(new AddPartCommand(part));
            } finally {
                DocManager.Inst.EndUndoGroup();
            }
            Preferences.Default.RecentSingers.Remove(singer.Id);
            Preferences.Default.RecentSingers.Insert(0, singer.Id);
            if (Preferences.Default.RecentSingers.Count > 16) Preferences.Default.RecentSingers.RemoveRange(16, Preferences.Default.RecentSingers.Count - 16);
            Preferences.Save();
            showTrack(track.TrackNo);
        }

        static void ShowMenu(TrackTab tab, Control anchor) {
            var header = tab.Menu();
            ShowPicker(new SingerFlyoutViewModel(() => header.Singer, header.SelectSingerCommand), anchor, Advanced(header, tab));
        }

        public static bool SingerMenuOpen { get; private set; }

        static void ShowPicker(SingerFlyoutViewModel singers, Control anchor, Control? advanced = null) {
            try {
                var content = new SingerFlyout { DataContext = singers };
                var footer = new StackPanel();
                var flyout = new Flyout {
                    Placement = PlacementMode.BottomEdgeAlignedLeft,
                    ShowMode = FlyoutShowMode.Standard,
                };
                if (SingerManager.Inst.Singers.Count == 0) {
                    var install = new Button { Content = "Install singer…", Margin = new Thickness(0, 4, 0, 0) };
                    install.Click += (_, _) => { flyout.Hide(); InstallSinger(); };
                    footer.Children.Add(install);
                }
                if (advanced != null) footer.Children.Add(advanced);
                DockPanel.SetDock(footer, Dock.Bottom);
                flyout.Content = new DockPanel { Children = { footer, content } };
                flyout.FlyoutPresenterClasses.Add("singerFlyout");
                singers.CloseRequested += flyout.Hide;
                // Opening puts the keyboard on the footer's first button, and the flyout moves it to its search box
                // only on a later dispatcher turn, which can come well after under load. A host that pressed Return
                // before then would press that button, so the menu reports itself open only while its search box
                // has the keyboard.
                var search = content.FindControl<TextBox>("SearchBox");
                void Report() => SingerMenuOpen = flyout.IsOpen && (search == null || search.IsFocused);
                if (search != null) {
                    search.GotFocus += (_, _) => Report();
                    search.LostFocus += (_, _) => Report();
                }
                flyout.Opened += (_, _) => { DocManager.Inst.AddSubscriber(singers); Report(); };
                flyout.Closed += (_, _) => { SingerMenuOpen = false; DocManager.Inst.RemoveSubscriber(singers); };
                content.FitToScreen(anchor);
                flyout.ShowAt(anchor);
                search?.Focus();
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        static async void InstallSinger() {
            var setup = new SingerSetupDialog { Title = "Install singer" };
            try {
                setup.Show(EmbeddedHost.DialogOwner());
                var file = await FilePicker.OpenFileAboutSinger(setup, "menu.tools.singer.install", FilePicker.ArchiveFiles);
                if (file == null) { setup.Close(); return; }
                if (file.EndsWith(Core.Vogen.VogenSingerInstaller.FileExt)) {
                    Core.Vogen.VogenSingerInstaller.Install(file);
                    setup.Close();
                } else if (file.EndsWith(PackageManager.OudepExt)) {
                    await PackageManager.Inst.InstallFromFileAsync(file);
                    setup.Close();
                } else {
                    setup.DataContext = new SingerSetupViewModel { ArchiveFilePath = file };
                }
            } catch (Exception e) {
                setup.Close();
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        // The phonemizer and renderer, which follow the singer unless chosen here.
        static Control Advanced(TrackHeaderViewModel header, TrackTab tab) {
            header.RefreshPhonemizers();
            header.RefreshRenderers();
            var renderers = header.RenderersMenuItems ?? Array.Empty<MenuItemViewModel>();
            // Closed, though OpenUtau's theme opens expanders, so that the singers come first.
            return new Expander {
                Header = "Advanced",
                IsExpanded = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 4, 0, 0),
                Content = new StackPanel {
                    Spacing = 4,
                    Children = {
                        Choice("Phonemizer", header.PhonemizerTag, header.PhonemizerMenuItems),
                        Choice("Renderer", tab.Renderer, renderers),
                    },
                },
            };
        }

        static Control Choice(string label, string value, IEnumerable<MenuItemViewModel>? items) {
            var list = items?.ToList() ?? new List<MenuItemViewModel>();
            var name = new TextBlock { Text = label, Width = 90, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(name, Dock.Left);
            return new DockPanel {
                Children = {
                    name,
                    new Button {
                        Content = $"{value} ▾",
                        IsEnabled = list.Count > 0,
                        Flyout = new MenuFlyout { ItemsSource = list.Select(Item).ToArray() },
                    },
                },
            };
        }

        static MenuItem Item(MenuItemViewModel item) => new() {
            Header = item.Header,
            Command = item.Command,
            CommandParameter = item.CommandParameter,
            ItemsSource = item.Items?.Select(Item).ToArray(),
        };
    }

    /// <summary>A track's tab in the <see cref="TrackBar"/>.</summary>
    public sealed record TrackTab {
        readonly Guid id;

        internal TrackTab(TrackDoc track, bool shown) {
            id = track.Id;
            TrackNo = track.TrackNo;
            Shown = shown;
            var singer = EmbeddedNotes.InstalledSinger(track);
            HasSinger = singer != null;
            Text = $"{track.TrackName} · {singer?.LocalizedName ?? "No singer"}";
            var renderer = Core.Render.Renderers.GetRendererName(track);
            Renderer = string.IsNullOrEmpty(renderer) ? "None" : renderer;
        }

        public int TrackNo { get; }
        public bool HasSinger { get; }
        /// <summary>The track's name and its singer's, such as "Singer 1 · Kasane Teto EN".</summary>
        public string Text { get; }
        /// <summary>The renderer's name, or "None".</summary>
        public string Renderer { get; }
        /// <summary>Whether the piano roll shows a part of the track.</summary>
        public bool Shown { get; }

        /// <summary>A new track header model for the tab's menu, whose commands choose the singer, phonemizer and
        /// renderer as the track header does.</summary>
        public TrackHeaderViewModel Menu() => new TrackHeaderViewModel(id);
    }
}
