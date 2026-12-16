using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Avalonia.Media;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.Embedding;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.UiTest {
    /// <summary>
    /// What the embedded host does in the piano roll. The host's native entry points need an app that hosts .NET,
    /// so these call the managed code behind them on a piano roll in a window of its own.
    /// </summary>
    public class EmbeddedHostTest {
        // Track 0 has a short part at the start and a long part after a gap. Track 1 has a part of its own.
        // WithPianoRoll validates it once OpenUtau has started, so that phonemes are asked for.
        static UProject Project(out UVoicePart first, out UVoicePart second) {
            var project = Core.Format.Ustx.Create();
            project.tracks.Add(new UTrack(project) { TrackNo = 1 });
            first = AddPart(project, 0, 0, 4);
            second = AddPart(project, 0, 19200, 160);
            AddPart(project, 1, 1920, 8);
            project.AfterLoad();
            // Without a singer, OpenUtau phonemizes to nothing. Missing, a singer's lyrics are sung as they are.
            foreach (var track in project.tracks) {
                track.Singer = USinger.CreateMissing("test");
            }
            return project;
        }

        // A singer with no voicebank that has an oto for every lyric, so its notes become phrases to render.
        sealed class TestSinger : USinger {
            public TestSinger() {
                found = true;
                loaded = true;
            }
            public override string Id => "test";
            public override string Name => "test";
            public override USingerType SingerType => USingerType.Classic;
            public override IList<USubbank> Subbanks { get; } = new List<USubbank>();
            public override bool TryGetOto(string phoneme, out UOto oto) {
                oto = new UOto();
                return true;
            }
            // The phonemizer sings each lyric as it is.
            public override bool TryGetMappedOto(string phoneme, int tone, string color, out UOto oto) {
                oto = default!;
                return false;
            }
        }

        // Renders each phrase as silence, at once.
        sealed class SilentRenderer : IRenderer {
            public const string Name = "SILENT";
            public USingerType SingerType => USingerType.Classic;
            public bool SupportsExpression(UExpressionDescriptor descriptor) => false;
            public RenderResult Layout(RenderPhrase phrase) => new() {
                leadingMs = phrase.leadingMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = phrase.leadingMs + phrase.durationMs,
            };
            public Task<RenderResult> Render(RenderPhrase phrase, Progress progress, int trackNo,
                    CancellationTokenSource cancellation, bool isPreRender = false,
                    RenderPhraseEvents? renderEvents = null) {
                var result = Layout(phrase);
                result.samples = new float[(int)(result.estimatedLengthMs * 44100 / 1000)];
                return Task.FromResult(result);
            }
            public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) => new();
            public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) =>
                Array.Empty<UExpressionDescriptor>();
            public override string ToString() => Name;
        }

        // Gives each track the singer and renderer above, so OpenUtau renders the project's parts.
        static UProject Renderable(UProject project) {
            foreach (var track in project.tracks) {
                track.Singer = new TestSinger();
                track.RendererSettings = new URenderSettings {
                    renderer = SilentRenderer.Name,
                    Renderer = new SilentRenderer(),
                };
            }
            return project;
        }

        internal static UVoicePart AddPart(UProject project, int trackNo, int position, int count) {
            var part = new UVoicePart { trackNo = trackNo, position = position, name = $"part at {position}" };
            for (int i = 0; i < count; ++i) {
                var note = project.CreateNote(60 + i % 5, i * 480, 480);
                note.lyric = "a";
                part.notes.Add(note);
            }
            part.Duration = count * 480;
            project.parts.Add(part);
            return part;
        }

        // Loads the project, opens a part and shows the piano roll at about the size SVCoverEditor gives it.
        // beforeShow runs while the piano roll has no size yet, as when a call queued before OpenUtau was ready runs.
        // Afterwards the project is replaced by an empty one with no changes, as other tests expect.
        static void WithPianoRoll(UProject project, UVoicePart part, Action<PianoRoll> test,
                Action<PianoRoll>? beforeShow = null) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            // Embedded OpenUtau has no main window, which would validate edits on its frames.
            DocManager.Inst.RequestFrame = null;
            project.ValidateFull();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            // As in OpenUtau, the view model is built off the UI thread.
            var vm = System.Threading.Tasks.Task.Run(() => new PianoRollViewModel()).Result;
            var pianoRoll = new PianoRoll(vm);
            pianoRoll.InitializePianoRollWindowAsync();
            pianoRoll.ViewModel.PlaybackViewModel = new PlaybackViewModel();
            var window = new Window { Width = 1200, Height = 700, Content = pianoRoll };
            try {
                DocManager.Inst.ExecuteCmd(new LoadPartNotification(part, project, part.position));
                HeadlessUi.Flush();
                beforeShow?.Invoke(pianoRoll);
                window.Show();
                HeadlessUi.Flush();
                test(pianoRoll);
                // Phonemes arriving after the project is replaced would belong to no project.
                WaitForPhonemes(project);
            } finally {
                foreach (var visual in pianoRoll.GetVisualDescendants()) {
                    if (visual is ICmdSubscriber subscriber) {
                        DocManager.Inst.RemoveSubscriber(subscriber);
                    }
                    if (visual is Control control && control.DataContext is ICmdSubscriber dcSubscriber) {
                        DocManager.Inst.RemoveSubscriber(dcSubscriber);
                    }
                }
                window.Close();
                DocManager.Inst.RemoveSubscriber(pianoRoll);
                DocManager.Inst.RemoveSubscriber(vm);
                DocManager.Inst.RemoveSubscriber(vm.NotesViewModel);
                DocManager.Inst.RemoveSubscriber(vm.CurveViewModel);
                if (vm.PlaybackViewModel != null) {
                    DocManager.Inst.RemoveSubscriber(vm.PlaybackViewModel);
                }
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Flush();
            }
        });

        [Fact]
        public void ShowcaseShowsThePlayheadWhileTheHostPlays() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => {
                var line = roll.FindControl<Control>("PlayPosLine")!;
                Assert.False(line.IsVisible);
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(false);
                stage.Update("steer=1\tscroll=smooth\tbar=2\tswitches=0:1", 1);
                HeadlessUi.Flush();
                Assert.False(line.IsVisible);
                var canvas = roll.GetVisualDescendants().OfType<Control>().First(c => c.GetType().Name == "NotesCanvas");
                var drawing = new DrawingGroup();
                using (var context = drawing.Open()) canvas.Render(context);
                var lines = drawing.Children.OfType<GeometryDrawing>().Select(d => d.Geometry!.Bounds)
                    .Where(b => b.Width < 0.01 && b.Height > canvas.Bounds.Height * 0.9);
                var painted = Assert.Single(lines);
                Assert.InRange(Math.Abs(painted.X - roll.ViewModel.NotesViewModel.PlayPosX), 0, 0.01);
                stage.End();
                Assert.False(line.IsVisible);
            });
        }

        [Fact]
        public void ShowcaseCoalescesHostUpdatesUntilTheRenderFrame() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => {
                var vm = roll.ViewModel.NotesViewModel;
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(false);
                const string plan = "steer=1\tscroll=smooth\tbar=2\tswitches=0:1";
                stage.Update(plan, 1);
                double left = vm.TickOffset;
                stage.RequestFrame(plan, 2, roll);
                stage.RequestFrame(plan, 3, roll);
                Assert.Equal(left, vm.TickOffset);
                Assert.Empty(stage.RenderedFrame);
                HeadlessUi.Flush();
                Assert.Equal(project.timeAxis.MsPosToNonExactTickPos(600), vm.Part!.position + vm.TickOffset, 6);
                stage.RequestFrame(plan, 4, roll);
                stage.End();
                double restored = vm.TickOffset;
                HeadlessUi.Flush();
                Assert.Equal(restored, vm.TickOffset);
            });
        }

        [Theory]
        [InlineData("smooth")]
        [InlineData("phrases")]
        public void ShowcaseKeepsEveryFrameOnTheHostClock(string scrolling) {
            var project = Core.Format.Ustx.Create();
            var part = AddPart(project, 0, 0, 40);
            project.AfterLoad();
            WithPianoRoll(project, part, roll => {
                var vm = roll.ViewModel.NotesViewModel;
                var prefs = OpenUtau.Core.Util.Preferences.Default;
                int autoScroll = prefs.PlaybackAutoScroll;
                prefs.PlaybackAutoScroll = 1;
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(true);
                HeadlessUi.Flush();
                try {
                    var plan = $"steer=1\tscroll={scrolling}\tbar=2\tshown=1\tswitches=0:1\tlines=1 0:0.5 0.5:1,1 2:2.5 2.5:3,1 4:4.5 4.5:5,1 6:6.5 6.5:7";
                    double previousLeft = double.NegativeInfinity, previousWorld = double.NegativeInfinity;
                    for (int frame = 0; frame < 960; ++frame) {
                        double hostSeconds = frame / 120.0;
                        stage.Update(plan, hostSeconds);
                        double left = vm.TickOffset, width = vm.TickWidth;
                        double expectedX = (project.timeAxis.MsPosToTickPos(hostSeconds * 1000) - part.position - left) * width;
                        Assert.InRange(Math.Abs(vm.PlayPosX - expectedX), 0, 1);
                        Assert.InRange(Math.Abs(Canvas.GetLeft(roll.FindControl<Control>("PlayPosLine")!) - expectedX), 0, 1);
                        int coarseTick = project.timeAxis.MsPosToTickPos(Math.Max(0, Math.Floor(hostSeconds * 8) / 8 - 0.125) * 1000);
                        DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(coarseTick));
                        HeadlessUi.Flush();
                        Assert.Equal(left, vm.TickOffset);
                        Assert.Equal(width, vm.TickWidth);
                        Assert.InRange(Math.Abs(vm.PlayPosX - expectedX), 0, 1);
                        Assert.False(roll.FindControl<Control>("PlayPosHighlight")!.IsVisible);
                        Assert.True(left >= previousLeft - 0.001);
                        double world = left + vm.PlayPosX / width;
                        Assert.True(world >= previousWorld - 0.001);
                        previousLeft = left;
                        previousWorld = world;
                        Assert.Equal(1, prefs.PlaybackAutoScroll);
                    }
                } finally {
                    stage.End();
                    Assert.Equal(1, prefs.PlaybackAutoScroll);
                    prefs.PlaybackAutoScroll = autoScroll;
                }
            });
        }

        [Fact]
        public void ShowcasePublishesNoIntermediatePlayheadWhileMovingTheCamera() {
            var project = Core.Format.Ustx.Create();
            var part = AddPart(project, 0, 0, 40);
            project.AfterLoad();
            WithPianoRoll(project, part, roll => {
                var vm = roll.ViewModel.NotesViewModel;
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(true);
                HeadlessUi.Flush();
                const string plan = "steer=1\tscroll=smooth\tbar=2\tswitches=0:1";
                stage.Update(plan, 0);
                double before = vm.PlayPosX;
                double tick = project.timeAxis.MsPosToNonExactTickPos(2000);
                vm.BeginHostFrame(tick);
                vm.TickOffset += 480;
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(0));
                Assert.Equal(before, vm.PlayPosX);
                vm.EndHostFrame();
                Assert.Equal((tick - part.position - vm.TickOffset) * vm.TickWidth, vm.PlayPosX);
                stage.End();
            });
        }

        [Fact]
        public void ShowcaseOwnsTheViewportUntilEditingResumes() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => {
                var vm = roll.ViewModel.NotesViewModel;
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(false);
                stage.Update("steer=1\tscroll=smooth\tbar=2\tswitches=0:1", 1);
                double left = vm.TickOffset, width = vm.TickWidth;
                vm.TickOffset = left + 480;
                vm.TickWidth = width * 2;
                Assert.Equal(left, vm.TickOffset);
                Assert.Equal(width, vm.TickWidth);
                stage.End();
                vm.TickOffset = 480;
                vm.TickWidth = 0.4;
                Assert.Equal(480, vm.TickOffset);
                Assert.Equal(0.4, vm.TickWidth);
            });
        }

        [Fact]
        public void ShowcaseEndReleasesTheHostClockAndRestoresTheHighlight() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => {
                var vm = roll.ViewModel.NotesViewModel;
                var highlight = roll.FindControl<Control>("PlayPosHighlight")!;
                highlight.SetCurrentValue(Control.IsVisibleProperty, true);
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(false);
                stage.Update("steer=1\tscroll=smooth\tbar=2\tswitches=0:1", 1);
                stage.End();
                stage.End();
                Assert.True(highlight.IsVisible);
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(240, pause: true));
                Assert.Equal((240 - first.position - vm.TickOffset) * vm.TickWidth, vm.PlayPosX);
            });
        }

        const string DarkHostTheme = """{"dark": true, "colors": {"BackgroundColor": "#1C1C1C", "AccentColor1": "#5A7A2B", "SystemAccentColor": "#B7DB78"}}""";
        const string LightHostTheme = """{"dark": false, "colors": {"BackgroundColor": "#E6E4DC", "AccentColor1": "#36695D"}}""";

        // A brush's colour in the application's resources, which the roll's controls and canvases draw with.
        static Color Drawn(string brush) => ((ISolidColorBrush)Application.Current!.FindResource(brush)!).Color;

        static void WithPreferredTheme(string name, Action test) {
            var saved = OpenUtau.Core.Util.Preferences.Default.ThemeName;
            var trackColor = OpenUtau.Core.Util.Preferences.Default.UseTrackColor;
            try {
                OpenUtau.Core.Util.Preferences.Default.ThemeName = name;
                OpenUtau.Core.Util.Preferences.Default.UseTrackColor = false;
                OpenUtau.App.App.SetTheme();
                test();
            } finally {
                EmbeddedHost.UseTheme(null);
                OpenUtau.Core.Util.Preferences.Default.ThemeName = saved;
                OpenUtau.Core.Util.Preferences.Default.UseTrackColor = trackColor;
                OpenUtau.App.App.SetTheme();
            }
        }

        [Fact]
        public void EmbeddedUiScaleIgnoresStandalonePreference() => HeadlessUi.Run(() => {
            var previousScale = Core.Util.Preferences.Default.UiScale;
            var previousEmbedded = App.App.Embedded;
            try {
                Core.Util.Preferences.Default.UiScale = 1.5;
                App.App.Embedded = true;
                App.App.InitializeUiScale();
                Assert.Equal(1.0, (double)Application.Current!.Resources["UiScale"]!);
            } finally {
                App.App.Embedded = previousEmbedded;
                Core.Util.Preferences.Default.UiScale = previousScale;
                App.App.SetUiScale(previousScale);
            }
        });

        [Fact]
        public void HostThemeColoursTheRollAndKeepsThePreferredTheme() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => WithPreferredTheme("Light", () => {
                Application.Current!.Resources["ThemeTransparencyLevelHint"] = OpenUtau.Colors.CustomTheme.ParseTransparency("Blur");
                EmbeddedHost.UseTheme(DarkHostTheme);
                HeadlessUi.Flush();
                Assert.Equal(Avalonia.Styling.ThemeVariant.Dark, Application.Current!.RequestedThemeVariant);
                Assert.Equal(true, Application.Current.FindResource("IsDarkMode"));
                Assert.Equal(OpenUtau.Colors.CustomTheme.ParseTransparency("Transparent"), Application.Current.FindResource("ThemeTransparencyLevelHint"));
                Assert.Equal(Color.Parse("#1C1C1C"), Drawn("SystemControlBackgroundAltHighBrush"));
                Assert.Equal(Color.Parse("#5A7A2B"), Drawn("AccentBrush1"));
                Assert.Equal(Color.Parse("#B7DB78"), Drawn("SelectedTrackAccentBrush"));
                var hostAccent = Application.Current.FindResource("SelectedTrackAccentBrush");
                // A colour the host leaves out is the Dark theme's, not the Light theme the preferences name.
                Assert.Equal(Color.Parse("#CDCAD4"), Drawn("SystemControlForegroundBaseHighBrush"));
                Assert.Equal("Light", OpenUtau.Core.Util.Preferences.Default.ThemeName);

                // OpenUtau sets its theme again itself, as after installing a package.
                OpenUtau.App.App.SetTheme();
                HeadlessUi.Flush();
                Assert.Equal(Color.Parse("#5A7A2B"), Drawn("AccentBrush1"));

                EmbeddedHost.UseTheme(null);
                HeadlessUi.Flush();
                Assert.Equal(Avalonia.Styling.ThemeVariant.Light, Application.Current.RequestedThemeVariant);
                Assert.Equal(Color.Parse("#FFFFFF"), Drawn("SystemControlBackgroundAltHighBrush"));
                // OpenUtau's own track colours belong to the UI thread of the test that first used them, so this
                // compares the brush rather than reading its colour.
                Assert.NotSame(hostAccent, Application.Current.FindResource("SelectedTrackAccentBrush"));
            }));
        }

        [Fact]
        public void HostThemeRefusesAColourOpenUtauHasNot() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => WithPreferredTheme("Light", () => {
                EmbeddedHost.UseTheme(LightHostTheme);
                HeadlessUi.Flush();
                Assert.Equal(Color.Parse("#36695D"), Drawn("AccentBrush1"));
                Assert.Throws<ArgumentException>(() => EmbeddedHost.UseTheme(
                    """{"dark": true, "colors": {"BackgroundColor": "#000000", "NoSuchColor": "#FF0000"}}"""));
                Assert.Throws<ArgumentException>(() => EmbeddedHost.UseTheme(
                    """{"dark": true, "colors": {"BackgroundColor": "not a colour"}}"""));
                HeadlessUi.Flush();
                Assert.Equal(Avalonia.Styling.ThemeVariant.Light, Application.Current!.RequestedThemeVariant);
                Assert.Equal(Color.Parse("#E6E4DC"), Drawn("SystemControlBackgroundAltHighBrush"));
            }));
        }

        [Fact]
        public void ShowcaseKeepsTheHostsColours() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => WithPreferredTheme("Light", () => {
                EmbeddedHost.UseTheme(DarkHostTheme);
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(false);
                HeadlessUi.Flush();
                Assert.Equal(Color.Parse("#1C1C1C"), Drawn("SystemControlBackgroundAltHighBrush"));
                // The standalone OpenUtau shares these preferences, so the Stage leaves their theme alone.
                Assert.Equal("Light", OpenUtau.Core.Util.Preferences.Default.ThemeName);
                stage.End();
                HeadlessUi.Flush();
                Assert.Equal(Color.Parse("#1C1C1C"), Drawn("SystemControlBackgroundAltHighBrush"));
                Assert.Equal("Light", OpenUtau.Core.Util.Preferences.Default.ThemeName);
            }));
        }

        [Fact]
        public void ShowcaseHidesEditingTipsAndRestoresTheirChoice() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => {
                var vm = roll.ViewModel.NotesViewModel;
                vm.ShowTips = true;
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(false);
                Assert.False(vm.ShowTips);
                stage.End();
                Assert.True(vm.ShowTips);
            });
        }

        [Fact]
        public void ShowcaseTurnsToTheNextPhraseBeforeItsFirstWord() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => {
                roll.ViewModel.NotesViewModel.ShowNoteParams = false;
                HeadlessUi.Flush();
                Assert.True(roll.ViewModel.NotesViewModel.Bounds.Width > 900);
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(false);
                const string plan = "steer=1\tscroll=phrases\tpitch=1\tshown=1\tstill=1\tswitches=0:1\tlines=1 0:0.5,1 1.5:2";
                stage.Update(plan, 0);
                var vm = roll.ViewModel.NotesViewModel;
                var left = vm.TickOffset;
                stage.Update(plan, 0.8);
                Assert.Equal(left, vm.TickOffset);
                stage.Update(plan, 1.1);
                Assert.True(vm.TickOffset > left + 400);
                stage.End();
            });
        }

        [Fact]
        public void ShowcaseKeepsTheCurrentPartUntilTheNextPartIsOnItsPage() {
            var project = Core.Format.Ustx.Create();
            var first = AddPart(project, 0, 0, 4);
            var next = AddPart(project, 0, 3840, 2);
            project.AfterLoad();
            WithPianoRoll(project, first, roll => {
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(true);
                const string plan = "steer=1\tscroll=phrases\tbar=2\tswitches=0:1\tlines=1 0:1 1:2,1 4:4.5 4.5:5";
                stage.Update(plan, 0.5);
                double left = roll.ViewModel.NotesViewModel.TickOffset;
                stage.Update(plan, 2.02);
                Assert.Same(first, roll.ViewModel.NotesViewModel.Part);
                Assert.Equal(left, roll.ViewModel.NotesViewModel.TickOffset);
                stage.Update(plan, 3.6);
                Assert.Same(next, roll.ViewModel.NotesViewModel.Part);
                stage.End();
            });
        }

        [Theory]
        [InlineData("smooth")]
        [InlineData("phrases")]
        public void ShowcaseShowsTheUpcomingPartDuringTheGap(string scrolling) {
            var project = Core.Format.Ustx.Create();
            var first = AddPart(project, 0, 0, 2);
            var next = AddPart(project, 0, 1920, 2);
            project.AfterLoad();
            WithPianoRoll(project, first, roll => {
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(true);
                stage.Update($"steer=1\tscroll={scrolling}\tbar=2\tswitches=0:1\tlines=1 0:0.5 0.5:1,1 2:2.5 2.5:3", 1.6);
                Assert.Same(next, roll.ViewModel.NotesViewModel.Part);
                stage.End();
                Assert.Same(first, roll.ViewModel.NotesViewModel.Part);
            });
        }

        [Fact]
        public void ShowcaseFollowsSingersAndKeepsEachPhraseInAStillFrame() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => {
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(false);
                const string plan = "steer=1\tscroll=phrases\tpitch=1\tbar=2\tshown=1\tmiddle=0.4\tswitches=0:1,2:2\tlines=1 0:0.5 0.5:1,2 2:2.5 2.5:3";
                stage.Update(plan, 0.2);
                var vm = roll.ViewModel.NotesViewModel;
                var left = vm.TickOffset;
                stage.Update(plan, 0.7);
                Assert.Equal(left, vm.TickOffset);
                stage.Update(plan, 2.1);
                Assert.Equal(1, vm.Part!.trackNo);
                Assert.InRange(vm.TickWidth * 960, 240, 321);
                stage.End();
            });
        }

        [Fact]
        public void ShowcaseShowsTheHostsWindowAcrossTheRoll() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => {
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(false);
                const string plan = "steer=1\tscroll=phrases\tpitch=1\tbar=2\tshown=1\tmiddle=0.5\tswitches=0:1\tlines=1 0:0.5 0.5:1\twindow=0.25:3.25";
                stage.Update(plan, 0.2);
                var vm = roll.ViewModel.NotesViewModel;
                var axis = project.timeAxis;
                double Seconds(double ticks) => axis.TickPosToMsPos(ticks) / 1000;
                double offset = vm.Part!.position + vm.TickOffset;
                Assert.Equal(0.25, Seconds(offset), 3);
                Assert.Equal(3.25, Seconds(offset + vm.ViewportTicks), 3);
                stage.Update(plan, 0.7);
                Assert.Equal(offset, vm.Part.position + vm.TickOffset, 3);
                stage.End();
            });
        }

        [Fact]
        public void ShowcaseHidesChromeAndRestoresItsLayout() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => {
                var vm = roll.ViewModel.NotesViewModel;
                vm.ShowPhoneme = vm.ShowWaveform = true;
                var before = roll.ViewModel.NotesViewModel.Bounds;
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(true);
                Assert.False(vm.ShowPhoneme);
                Assert.False(vm.ShowWaveform);
                HeadlessUi.Flush();
                Assert.True(roll.ViewModel.NotesViewModel.Bounds.Height > before.Height + 100);
                stage.End();
                Assert.True(vm.ShowPhoneme);
                Assert.True(vm.ShowWaveform);
                HeadlessUi.Flush();
                Assert.Equal(before, roll.ViewModel.NotesViewModel.Bounds);
            });
        }

        [Fact]
        public void ShowcaseRestoresTheShownPartAndItsScrollAndZoom() {
            var project = Project(out var first, out var second);
            WithPianoRoll(project, first, roll => {
                var vm = roll.ViewModel.NotesViewModel;
                vm.TickWidth = 0.3;
                vm.TickOffset = 240;
                vm.TrackHeight = 18;
                vm.TrackOffset = 50;
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(true);
                EmbeddedHost.ShowPartIn(roll, 1, 1920);
                vm.SetHostViewport(0.7, 900);
                vm.TrackOffset = 30;
                stage.End();
                Assert.Same(first, vm.Part);
                Assert.Equal(0.3, vm.TickWidth);
                Assert.Equal(240, vm.TickOffset);
                Assert.Equal(18, vm.TrackHeight);
                Assert.Equal(50, vm.TrackOffset);
            });
        }

        [Fact]
        public void NoteBatchChangesTwoPartsAndOneUndoRestoresBoth() {
            var project = Project(out var first, out var second);
            WithPianoRoll(project, first, pianoRoll => {
                var a = first.notes.First();
                var b = second.notes.First();
                var beforeA = a.lyric;
                var beforeB = b.lyric;
                object edit(UVoicePart part, UNote note, string lyric) => new {
                    track = part.trackNo, group = EmbeddedNoteEdits.Id(part), offset = part.position,
                    before = new[] { new { position = note.position, duration = note.duration, tone = note.tone, lyric = note.lyric } },
                    after = new[] { new { position = note.position, duration = note.duration, tone = note.tone + 2, lyric } }
                };
                var request = JsonSerializer.Serialize(new[] { edit(first, a, "new first"), edit(second, b, "new second") });
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(project, request));
                Assert.Equal("new first", first.notes.First().lyric);
                Assert.Equal("new second", second.notes.First().lyric);
                DocManager.Inst.Undo();
                Assert.Equal(beforeA, first.notes.First().lyric);
                Assert.Equal(beforeB, second.notes.First().lyric);
                Assert.Equal(a.tone, first.notes.First().tone);
                Assert.Equal(b.tone, second.notes.First().tone);
            });
        }

        [Fact]
        public void StaleSourcePartMoveRefusesTheWholeNoteBatch() {
            var project = Project(out var first, out var second);
            WithPianoRoll(project, first, pianoRoll => {
                var a = first.notes.First();
                var b = second.notes.First();
                var request = JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(first), offset = first.position,
                    before = new[] { new { position = a.position, duration = a.duration, tone = a.tone, lyric = a.lyric } },
                    after = new[] { new { position = a.position, duration = a.duration, tone = 72, lyric = "changed" } },
                    source = new[] { new { group = EmbeddedNoteEdits.Id(second), offset = second.position,
                        position = b.position, duration = b.duration, tone = b.tone, lyric = b.lyric } }
                } });
                second.position += 480;
                Assert.Equal("changed", EmbeddedNoteEdits.Apply(project, request));
                Assert.Same(a, first.notes.First());
                Assert.NotEqual("changed", a.lyric);
            });
        }

        [Fact]
        public void TwoEditsCannotPutTheirNotesInTheSameEmptySpace() {
            var project = Project(out var first, out var second);
            WithPianoRoll(project, first, pianoRoll => {
                var notes = first.notes.ToArray();
                var edits = notes.Select(note => new {
                    track = 0, group = EmbeddedNoteEdits.Id(first), offset = first.position,
                    before = new[] { new { position = note.position, duration = note.duration, tone = note.tone, lyric = note.lyric } },
                    after = new[] { new { position = 2400, duration = 480, tone = note.tone, lyric = note.lyric } }
                });
                Assert.Equal("occupied", EmbeddedNoteEdits.Apply(project, JsonSerializer.Serialize(edits)));
                Assert.Equal(notes, first.notes.ToArray());
            });
        }

        static string NoteEdit(UVoicePart part, IEnumerable<UNote> removed, params object[] after) => JsonSerializer.Serialize(new[] { new {
            track = part.trackNo, group = EmbeddedNoteEdits.Id(part), offset = part.position,
            before = removed.Select(n => new { position = n.position, duration = n.duration, tone = n.tone, lyric = n.lyric }),
            after
        } });

        static void GiveDetails(UProject project, UNote note) {
            note.pitch.data = new List<PitchPoint> { new PitchPoint(-40, 0), new PitchPoint(0, 12), new PitchPoint(10, -7) };
            note.vibrato.length = 55;
            note.tuning = 13;
            note.phonemeExpressions.Add(new UExpression(project.expressions[Core.Format.Ustx.VEL]) { index = 0, value = 140 });
            note.phonemeOverrides.Add(new UPhonemeOverride { index = 0, phoneme = "kept" });
        }

        static void AssertHasDetails(UNote note) {
            Assert.Equal(new[] { (-40f, 0f), (0f, 12f), (10f, -7f) }, note.pitch.data.Select(p => (p.X, p.Y)));
            Assert.Equal(55f, note.vibrato.length);
            Assert.Equal(13, note.tuning);
            var expression = Assert.Single(note.phonemeExpressions);
            Assert.Equal(140f, expression.value);
            Assert.NotNull(expression.descriptor);
            Assert.Equal("kept", Assert.Single(note.phonemeOverrides).phoneme);
        }

        [Fact]
        public void EmptiedPartTakesANewOrdinaryNote() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(project, NoteEdit(first, first.notes.ToArray())));
                Assert.Empty(first.notes);
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(project, NoteEdit(first, Array.Empty<UNote>(),
                    new { position = 240, duration = 120, tone = 64, lyric = "new" })));
                var made = Assert.Single(first.notes);
                Assert.Equal(new[] { 240, 120, 64 }, new[] { made.position, made.duration, made.tone });
                Assert.Equal(project.CreateNote().pitch.data.Select(p => (p.X, p.Y)), made.pitch.data.Select(p => (p.X, p.Y)));
                project.ValidateFull();
                HeadlessUi.Flush();
            });
        }

        [Fact]
        public void NewNoteAskedToCopyNothingTakesNothingFromTheNoteBesideIt() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                var kept = first.notes.First();
                GiveDetails(project, kept);
                var request = NoteEdit(first, new[] { kept },
                    new { position = kept.position, duration = kept.duration, tone = kept.tone, lyric = kept.lyric, from = 0 },
                    new { position = 19000, duration = 120, tone = 64, lyric = "new", from = -1 });
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(project, request));
                AssertHasDetails(first.notes.First());
                var made = first.notes.Last();
                Assert.Equal("new", made.lyric);
                Assert.Equal(project.CreateNote().pitch.data.Select(p => (p.X, p.Y)), made.pitch.data.Select(p => (p.X, p.Y)));
                Assert.Equal(0, made.tuning);
                Assert.Empty(made.phonemeExpressions);
                Assert.Empty(made.phonemeOverrides);
            });
        }

        [Fact]
        public void ReadStateBringsBackARemovedNotesDetailsAtItsNewPlace() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                var note = first.notes.First();
                GiveDetails(project, note);
                using var read = JsonDocument.Parse(EmbeddedNoteEdits.Snapshot(project, statesOf: 0));
                var state = read.RootElement.GetProperty("notes").EnumerateArray().First().GetProperty("state").GetString();
                var position = note.position;
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(project, NoteEdit(first, new[] { note })));
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(project, NoteEdit(first, Array.Empty<UNote>(),
                    new { position = position + 1, duration = 100, tone = 70, lyric = "back", state })));
                var back = first.notes.First();
                Assert.Equal(new[] { position + 1, 100, 70 }, new[] { back.position, back.duration, back.tone });
                Assert.Equal("back", back.lyric);
                AssertHasDetails(back);
                project.ValidateFull();
                HeadlessUi.Flush();
                DocManager.Inst.Undo();
                Assert.DoesNotContain(first.notes, n => n.lyric == "back");
            });
        }

        [Theory]
        [InlineData("{not: [closed")]
        [InlineData("just words")]
        [InlineData("position: 10")]
        [InlineData("pitch: {}\nvibrato: {}")]
        [InlineData("pitch: {snap_first: false}\nvibrato: {}")]
        [InlineData("pitch: {data: null}\nvibrato: {}")]
        [InlineData("pitch: {data: [null]}\nvibrato: {}")]
        [InlineData("pitch: {data: [{x: 0, y: 0}]}\nvibrato: {}\nphoneme_expressions: null")]
        [InlineData("pitch: {data: [{x: 0, y: 0}]}\nvibrato: {}\nphoneme_expressions: [null]")]
        [InlineData("pitch: {data: [{x: 0, y: 0}]}\nvibrato: {}\nphoneme_expressions: [{}]")]
        [InlineData("pitch: {data: [{x: 0, y: 0}]}\nvibrato: {}\nphoneme_overrides: null")]
        [InlineData("pitch: {data: [{x: 0, y: 0}]}\nvibrato: {}\nphoneme_overrides: [null]")]
        public void StateThatIsNoNoteRefusesTheBatch(string state) {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                var notes = first.notes.ToArray();
                Assert.Equal("bad-request", EmbeddedNoteEdits.Apply(project, NoteEdit(first, new[] { notes[0] },
                    new { position = 19000, duration = 120, tone = 64, lyric = "new", state })));
                Assert.Equal(notes, first.notes.ToArray());
            });
        }

        static UCurve PitchCurve(UProject project, UVoicePart part, int from, int to, int y) {
            var curve = new UCurve(project.expressions[Core.Format.Ustx.PITD]);
            for (var x = from; x <= to; x += 5) {
                curve.xs.Add(x);
                curve.ys.Add(y);
            }
            part.curves.Add(curve);
            return curve;
        }

        static (int x, int y)[] Samples(UVoicePart part, int from, int to) {
            var curve = part.curves.FirstOrDefault(c => c.abbr == Core.Format.Ustx.PITD);
            return Enumerable.Range(from, to - from + 1).Select(x => (x, curve?.Sample(x) ?? 0)).ToArray();
        }

        // The same points, each within a cent: a point the fork adds just outside a span holds the old curve's value in whole
        // cents, so a slope across the span's edge can round the other way.
        static void AssertNear(IEnumerable<(int x, int y)> expected, IEnumerable<(int x, int y)> actual) {
            Assert.Equal(expected.Select(p => p.x), actual.Select(p => p.x));
            Assert.All(expected.Zip(actual), p => Assert.InRange(p.Second.y, p.First.y - 1, p.First.y + 1));
        }

        static (int x, int y)[] Points(UVoicePart part) {
            var curve = part.curves.FirstOrDefault(c => c.abbr == Core.Format.Ustx.PITD);
            return curve == null ? Array.Empty<(int, int)>() : curve.xs.Zip(curve.ys).ToArray();
        }

        [Fact]
        public void PitchSpanReplacesThePartsCurveThereAloneAndOneUndoBringsItBackWithTheNote() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                PitchCurve(project, first, 0, 1915, 7);
                var was = Points(first);
                var note = first.notes.ElementAt(1);
                var request = JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(first), offset = first.position,
                    before = new[] { new { position = note.position, duration = note.duration, tone = note.tone, lyric = note.lyric } },
                    after = new[] { new { position = note.position, duration = note.duration, tone = note.tone + 2, lyric = note.lyric, from = 0 } },
                    pitch = new[] { new { from = 400, to = 600, xs = new[] { 400, 500, 600 }, ys = new[] { 100, 120, 140 } } }
                } });
                var sampled = Samples(first, 0, 2000);
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(project, request));
                Assert.Equal(note.tone + 2, first.notes.ElementAt(1).tone);
                Assert.Equal(new[] { (400, 100), (500, 120), (600, 140) }, Points(first).Where(p => p.x >= 400 && p.x <= 600));
                AssertNear(sampled.Where(p => p.x < 400 || p.x > 600), Samples(first, 0, 2000).Where(p => p.x < 400 || p.x > 600));
                DocManager.Inst.Undo();
                Assert.Equal(note.tone, first.notes.ElementAt(1).tone);
                Assert.Equal(was, Points(first));
            });
        }

        [Theory]
        [InlineData(new[] { 0, 1000 }, new[] { 100, 100 })]
        [InlineData(new[] { 0, 300 }, new[] { 100, 100 })]
        [InlineData(new[] { 700, 1000 }, new[] { 100, 100 })]
        [InlineData(new[] { 0, 399, 601, 1000 }, new[] { 100, 40, 40, 100 })]
        [InlineData(new[] { 0, 500, 1000 }, new[] { 0, 300, 0 })]
        [InlineData(new int[0], new int[0])]
        public void PitchSpanLeavesTheCurveAsItSamplesOutsideTheSpanAndUndoGivesItsPointsBack(int[] xs, int[] ys) {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                if (xs.Length > 0) first.curves.Add(new UCurve(project.expressions[Core.Format.Ustx.PITD]) { xs = xs.ToList(), ys = ys.ToList() });
                var was = Points(first);
                var sampled = Samples(first, 0, 1200);
                var request = JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(first), offset = first.position,
                    before = Array.Empty<object>(), after = Array.Empty<object>(),
                    pitch = new[] { new { from = 400, to = 600, xs = new[] { 400, 600 }, ys = new[] { 200, 200 } } }
                } });
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(project, request));
                var now = Samples(first, 0, 1200);
                Assert.All(now.Where(p => p.x >= 400 && p.x <= 600), p => Assert.Equal(200, p.y));
                AssertNear(sampled.Where(p => p.x < 400 || p.x > 600), now.Where(p => p.x < 400 || p.x > 600));
                DocManager.Inst.Undo();
                Assert.Equal(was, Points(first));
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PitchSpanKeepsAMarkedCurveTheHostsAndADrawnOneDrawnThroughUndo(bool drawn) {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                var curve = PitchCurve(project, first, 0, 1915, 7);
                EmbeddedNoteEdits.MarkPitch(project);
                if (drawn) curve.ys[10] = 30;
                var request = JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(first), offset = first.position,
                    before = Array.Empty<object>(), after = Array.Empty<object>(),
                    pitch = new[] { new { from = 400, to = 600, xs = new[] { 400, 600 }, ys = new[] { 200, 200 } } }
                } });
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(project, request));
                Assert.Equal(drawn, Drawn(project, first));
                DocManager.Inst.Undo();
                Assert.Equal(drawn, Drawn(project, first));
                DocManager.Inst.Redo();
                Assert.Equal(drawn, Drawn(project, first));
            });
        }

        [Fact]
        public void PitchSpanOnAnUnmarkedPartWithoutPointsLeavesItTheHostsThroughUndo() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                string Span(int y) => JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(first), offset = first.position,
                    before = Array.Empty<object>(), after = Array.Empty<object>(),
                    pitch = new[] { new { from = 400, to = 600, xs = new[] { 400, 600 }, ys = new[] { y, y } } }
                } });
                Assert.False(Drawn(project, first));
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(project, Span(200)));
                Assert.False(Drawn(project, first));
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(project, Span(100)));
                Assert.False(Drawn(project, first));
                DocManager.Inst.Undo();
                DocManager.Inst.Undo();
                Assert.False(Drawn(project, first));
                DocManager.Inst.Redo();
                Assert.False(Drawn(project, first));
            });
        }

        static bool Drawn(UProject project, UVoicePart part) {
            using var read = JsonDocument.Parse(EmbeddedNoteEdits.Snapshot(project, statesOf: part.trackNo));
            return read.RootElement.GetProperty("references").EnumerateArray().Single(r => r.GetProperty("group").GetString() == EmbeddedNoteEdits.Id(part))
                .GetProperty("pitch").GetProperty("drawn").GetBoolean();
        }

        [Fact]
        public void PitchSpanAloneGivesAPartWithoutACurveOneWithinItsLimitsAndLeavesItsNotes() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                var notes = first.notes.ToArray();
                var request = JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(first), offset = first.position,
                    before = Array.Empty<object>(), after = Array.Empty<object>(),
                    pitch = new[] { new { from = 0, to = 10, xs = new[] { 0, 5, 10 }, ys = new[] { -5000, 30, 5000 } } }
                } });
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(project, request));
                Assert.Equal(notes, first.notes.ToArray());
                var limits = project.expressions[Core.Format.Ustx.PITD];
                Assert.Equal(new[] { (0, (int)limits.min), (5, 30), (10, (int)limits.max) }, Points(first));
                DocManager.Inst.Undo();
                Assert.Empty(Points(first));
            });
        }

        [Theory]
        [InlineData(400, 600, new[] { 300, 500 }, new[] { 1, 2 })]
        [InlineData(400, 600, new[] { 500, 700 }, new[] { 1, 2 })]
        [InlineData(400, 600, new[] { 500, 450 }, new[] { 1, 2 })]
        [InlineData(400, 600, new[] { 500, 500 }, new[] { 1, 2 })]
        [InlineData(400, 600, new[] { 500 }, new[] { 1, 2 })]
        [InlineData(600, 400, new int[0], new int[0])]
        public void PitchSpanThatIsNoSpanRefusesTheBatch(int from, int to, int[] xs, int[] ys) {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                PitchCurve(project, first, 0, 1915, 7);
                var was = Points(first);
                var notes = first.notes.ToArray();
                var note = notes[1];
                var request = JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(first), offset = first.position,
                    before = new[] { new { position = note.position, duration = note.duration, tone = note.tone, lyric = note.lyric } },
                    after = new[] { new { position = note.position, duration = note.duration, tone = note.tone + 2, lyric = note.lyric, from = 0 } },
                    pitch = new[] { new { from, to, xs, ys } }
                } });
                Assert.Equal("bad-request", EmbeddedNoteEdits.Apply(project, request));
                Assert.Equal(notes, first.notes.ToArray());
                Assert.Equal(was, Points(first));
            });
        }

        static void Seek(int tick) {
            DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(tick));
            HeadlessUi.Flush();
        }

        internal static void WaitForPhonemes(UProject project) {
            var clock = Stopwatch.StartNew();
            while (project.parts.OfType<UVoicePart>().Any(p => !p.PhonemesUpToDate)) {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "Phonemes didn't arrive");
                Thread.Sleep(10);
                HeadlessUi.Flush();
            }
        }

        static JsonElement Snapshot(UProject project) {
            using var json = JsonDocument.Parse(EmbeddedMix.Snapshot(project, false).json);
            return json.RootElement.Clone();
        }

        // Reads snapshots, as the application gets them while OpenUtau renders, until no part is rendering or failed.
        static JsonElement Rendered(UProject project) {
            var clock = Stopwatch.StartNew();
            while (true) {
                var snapshot = Snapshot(project);
                if (snapshot.GetProperty("rendering").GetInt32() == 0
                    && snapshot.GetProperty("failed").GetInt32() == 0) {
                    return snapshot;
                }
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Parts didn't render: {snapshot}");
                Thread.Sleep(10);
                HeadlessUi.Flush();
            }
        }

        // Starts a render pass once the phonemes are in, as an edit does, and waits for every part to render.
        static JsonElement RenderAll(UProject project) {
            WaitForPhonemes(project);
            DocManager.Inst.ExecuteCmd(new PreRenderNotification());
            return Rendered(project);
        }

        static void ChangeLyric(UVoicePart part, string lyric) {
            DocManager.Inst.StartUndoGroup("test");
            DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(part, part.notes.ElementAt(0), lyric));
            DocManager.Inst.EndUndoGroup();
            DocManager.Inst.FlushValidation();
        }

        // A part whose audio is current has no "outdated" at all.
        static void AssertCurrent(JsonElement part) => Assert.False(part.TryGetProperty("outdated", out _));

        static void AssertShown(NotesViewModel notesVm, IEnumerable<UNote> notes) {
            foreach (var note in notes) {
                Assert.InRange(note.position, notesVm.TickOffset, notesVm.TickOffset + notesVm.ViewportTicks);
                Assert.InRange(note.End, notesVm.TickOffset, notesVm.TickOffset + notesVm.ViewportTicks);
                double row = notesVm.TrackCount - 1 - note.tone;
                Assert.InRange(row, notesVm.TrackOffset, notesVm.TrackOffset + notesVm.ViewportTracks - 1);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RedoWithNoPartOpenRestoresTheUndonePart(bool anotherPart) {
            var project = Core.Format.Ustx.Create();
            var original = AddPart(project, 0, 0, 1);
            WithPianoRoll(project, original, pianoRoll => {
                var empty = Core.Format.Ustx.Create();
                if (anotherPart) empty.parts.Add(new UVoicePart { trackNo = 0, Duration = 1920 });
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(empty));
                var part = new UVoicePart { trackNo = 0, position = 1920, Duration = 1920 };
                DocManager.Inst.StartUndoGroup("test");
                DocManager.Inst.ExecuteCmd(new AddPartCommand(empty, part));
                DocManager.Inst.EndUndoGroup();
                DocManager.Inst.ExecuteCmd(new LoadPartNotification(part, empty, 0));
                DocManager.Inst.Undo();
                HeadlessUi.Flush();
                Assert.Equal(anotherPart ? 1 : 0, empty.parts.Count);
                Assert.Null(pianoRoll.ViewModel.NotesViewModel.Part);

                EmbeddedHost.BindEmptyEditorUndo(pianoRoll, pianoRoll);
                var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
                pianoRoll.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Z, KeyModifiers = command | KeyModifiers.Shift });
                HeadlessUi.Flush();

                Assert.Equal(anotherPart ? 2 : 1, empty.parts.Count);
                Assert.Contains(part, empty.parts);
                Assert.Same(part, pianoRoll.ViewModel.NotesViewModel.Part);
            });
        }

        [Fact]
        public void PlayheadScrollsThroughALongPart() {
            var project = Project(out _, out var part);
            WithPianoRoll(project, part, pianoRoll => {
                var notesVm = pianoRoll.ViewModel.NotesViewModel;
                var offsets = new List<double>();
                for (int tick = part.position; tick < part.position + 40 * 480; tick += 120) {
                    Seek(tick);
                    offsets.Add(notesVm.TickOffset);
                }
                Assert.Equal(0, offsets.First());
                Assert.True(offsets.Last() > notesVm.ViewportTicks, $"Scrolled only to {offsets.Last()}");
            });
        }

        [Fact]
        public void PianoRollCantScrollATrackShorterThanTheView() {
            // A track whose entire span fits in the view has nowhere to scroll.
            var project = Core.Format.Ustx.Create();
            var part = AddPart(project, 0, 0, 4);
            WithPianoRoll(project, part, pianoRoll => {
                var notesVm = pianoRoll.ViewModel.NotesViewModel;
                Assert.Equal(0, notesVm.HScrollBarMax, 6);
                for (int tick = 0; tick < part.End; tick += 240) {
                    Seek(tick);
                    Assert.Equal(0, notesVm.TickOffset, 6);
                }
            });
        }

        [Fact]
        public void PlayheadScrollsOverTheTracksNextPartWithoutSwitchingIt() {
            // With whole-track piano roll (#2585), playback past the open part keeps it open and scrolls over later parts.
            var project = Project(out var first, out var second);
            WithPianoRoll(project, first, pianoRoll => {
                var notesVm = pianoRoll.ViewModel.NotesViewModel;
                Assert.True(notesVm.HScrollBarMax > 0);
                Seek(first.position + 960);
                Assert.Same(first, notesVm.Part);
                Seek(first.End + 960);
                Assert.Same(first, notesVm.Part);
                Seek(second.position + 40 * 480);
                Assert.Same(first, notesVm.Part);
                Assert.True(notesVm.TickOffset > 0);
            });
        }

        [Fact]
        public void ShowTrackAtClampsSafelyWhenShortPartStartsAfterTickZero() {
            // When the whole track fits in the viewport and the part starts after 0, HScrollBarMax is negative.
            var project = Core.Format.Ustx.Create();
            var part = AddPart(project, 0, 1920, 4);
            WithPianoRoll(project, part, pianoRoll => {
                var notesVm = pianoRoll.ViewModel.NotesViewModel;
                Assert.True(notesVm.HScrollBarMax < 0);
                Assert.True(EmbeddedHost.ShowPartIn(pianoRoll, 0, part.position + 480));
                HeadlessUi.Flush();
                Assert.Same(part, notesVm.Part);
                Assert.InRange(notesVm.TickOffset, notesVm.HScrollBarMin, notesVm.HScrollBarMax);
            });
        }

        [Fact]
        public void ShowNotesOpensTheirPartSelectsAndScrollsToThem() {
            var project = Project(out var first, out var second);
            WithPianoRoll(project, first, pianoRoll => {
                var notesVm = pianoRoll.ViewModel.NotesViewModel;
                var wanted = second.notes.Skip(100).Take(3).ToList();
                var ticks = wanted.Select(n => second.position + n.position).ToList();
                // A tick naming a note of the first part, after the first found, is left out.
                ticks.Add(first.position + first.notes.Last().position);

                Assert.True(EmbeddedHost.ShowNotesIn(pianoRoll, 0, ticks, true));
                HeadlessUi.Flush();
                Assert.Same(second, notesVm.Part);
                Assert.Equal(wanted, notesVm.Selection.ToList());
                AssertShown(notesVm, wanted);
                // The first note starts about a quarter of the way across.
                Assert.Equal(0.25, (wanted[0].position - notesVm.TickOffset) / notesVm.ViewportTicks, 2);

                // Without selecting, the selection stays as it was.
                var others = second.notes.Skip(10).Take(1).ToList();
                Assert.True(EmbeddedHost.ShowNotesIn(pianoRoll, 0, new[] { second.position + others[0].position }, false));
                HeadlessUi.Flush();
                Assert.Equal(wanted, notesVm.Selection.ToList());
                AssertShown(notesVm, others);

                Assert.False(EmbeddedHost.ShowNotesIn(pianoRoll, 0, new[] { 7 }, true));
                Assert.False(EmbeddedHost.ShowNotesIn(pianoRoll, 5, ticks, true));
                Assert.Same(second, notesVm.Part);
                Assert.Equal(wanted, notesVm.Selection.ToList());
            });
        }

        [Fact]
        public void ShowNotesBeforeThePianoRollHasASizeScrollsOnceItHasOne() {
            var project = Project(out var first, out var second);
            var wanted = second.notes.Skip(100).Take(3).ToList();
            WithPianoRoll(project, first, beforeShow: pianoRoll => {
                Assert.Equal(0, pianoRoll.ViewModel.NotesViewModel.Bounds.Width);
                Assert.True(EmbeddedHost.ShowNotesIn(pianoRoll, 0, wanted.Select(n => second.position + n.position).ToList(), true));
            }, test: pianoRoll => {
                var notesVm = pianoRoll.ViewModel.NotesViewModel;
                Assert.Same(second, notesVm.Part);
                Assert.Equal(wanted, notesVm.Selection.ToList());
                AssertShown(notesVm, wanted);
                Assert.Equal(0.25, (wanted[0].position - notesVm.TickOffset) / notesVm.ViewportTicks, 2);
            });
        }

        [Fact]
        public void ShowTrackAtBeforeThePianoRollHasASizeCentresOnceItHasOne() {
            var project = Project(out var first, out var second);
            WithPianoRoll(project, first, beforeShow: pianoRoll => {
                Assert.True(EmbeddedHost.ShowPartIn(pianoRoll, 0, second.position + 80 * 480));
                // Asked again before it has a size, as the part is now open, it still centres.
                Assert.True(EmbeddedHost.ShowPartIn(pianoRoll, 0, second.position + 80 * 480));
            }, test: pianoRoll => {
                var notesVm = pianoRoll.ViewModel.NotesViewModel;
                Assert.Same(second, notesVm.Part);
                Assert.Equal(80 * 480, notesVm.TickOffset + notesVm.ViewportTicks / 2, 0);
            });
        }

        [Fact]
        public void ShowTrackAtThePartOpenAtItsStartCentresOnALaterTick() {
            // As when the app first shows a singer of the project it opened, whose part opened at its start.
            var project = Project(out _, out var second);
            WithPianoRoll(project, second, pianoRoll => {
                var notesVm = pianoRoll.ViewModel.NotesViewModel;
                Assert.Equal(0, notesVm.TickOffset);
                Assert.True(EmbeddedHost.ShowPartIn(pianoRoll, 0, second.position + 80 * 480));
                HeadlessUi.Flush();
                Assert.Same(second, notesVm.Part);
                Assert.Equal(80 * 480, notesVm.TickOffset + notesVm.ViewportTicks / 2, 0);
            });
        }

        [Fact]
        public void ShowTrackAtOpensThePartUnderTheTick() {
            var project = Project(out var first, out var second);
            var other = project.parts.OfType<UVoicePart>().Single(p => p.trackNo == 1);
            WithPianoRoll(project, first, pianoRoll => {
                var notesVm = pianoRoll.ViewModel.NotesViewModel;
                int tick = second.position + 80 * 480;
                Assert.True(EmbeddedHost.ShowPartIn(pianoRoll, 0, tick));
                HeadlessUi.Flush();
                Assert.Same(second, notesVm.Part);
                // The part opens centred on the tick.
                Assert.Equal(80 * 480, notesVm.TickOffset + notesVm.ViewportTicks / 2, 0);

                // A part already open stays where it is scrolled while the tick is in view, and otherwise centres on it,
                // so the view needn't page across to the play head as the song plays.
                notesVm.TickOffset = 1000;
                Assert.True(EmbeddedHost.ShowPartIn(pianoRoll, 0, second.position + 1000 + 480));
                Assert.Equal(1000, notesVm.TickOffset);
                Assert.True(EmbeddedHost.ShowPartIn(pianoRoll, 0, second.position + 120 * 480));
                HeadlessUi.Flush();
                Assert.Equal(120 * 480, notesVm.TickOffset + notesVm.ViewportTicks / 2, 0);

                // In a gap the part before it opens, and another track's part is found the same way.
                Assert.True(EmbeddedHost.ShowPartIn(pianoRoll, 0, first.End + 960));
                Assert.Same(first, notesVm.Part);
                Assert.True(EmbeddedHost.ShowPartIn(pianoRoll, 1, 0));
                Assert.Same(other, notesVm.Part);
                Assert.False(EmbeddedHost.ShowPartIn(pianoRoll, 5, 0));
                Assert.Same(other, notesVm.Part);
            });
        }

        [Fact]
        public void ShowTrackAtAnOpenPartMovesOnlyForATickPastTheViewsEdges() {
            var project = Project(out _, out var second);
            WithPianoRoll(project, second, pianoRoll => {
                var notesVm = pianoRoll.ViewModel.NotesViewModel;
                void Show(int at, double from, bool centres) {
                    notesVm.TickOffset = from;
                    Assert.True(EmbeddedHost.ShowPartIn(pianoRoll, 0, second.position + at));
                    HeadlessUi.Flush();
                    if (centres) {
                        Assert.Equal(at, notesVm.TickOffset + notesVm.ViewportTicks / 2, 0);
                    } else {
                        Assert.Equal(from, notesVm.TickOffset);
                    }
                }
                // The first tick shown is in view, and the one before it isn't.
                Show(20 * 480, 20 * 480, centres: false);
                Show(20 * 480 - 1, 20 * 480, centres: true);
                // The view ends where the next tick starts, which is out of view.
                double before = 40 * 480 - notesVm.ViewportTicks;
                Show(40 * 480 - 1, before, centres: false);
                Show(40 * 480, before, centres: true);
            });
        }

        [Fact]
        public void PhonemesArePendingUntilOpenUtauHasThemAndTheAppIsTold() {
            var project = Project(out var first, out _);
            var told = new List<int>();
            WithPianoRoll(project, first, pianoRoll => {
                try {
                    WaitForPhonemes(project);
                    EmbeddedHost.Listen(told.Add);
                    var note = first.notes.ElementAt(0);
                    DocManager.Inst.StartUndoGroup("test");
                    DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(first, note, "la"));
                    using (var json = JsonDocument.Parse(EmbeddedNotes.PhonemesJson(project))) {
                        Assert.True(json.RootElement.GetProperty("pending").GetBoolean());
                        Assert.True(json.RootElement.GetProperty("tracks")[0].GetProperty("pending").GetBoolean());
                    }
                    DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(first, first.notes.ElementAt(1), "li"));
                    DocManager.Inst.EndUndoGroup();
                    // Never told within a call into OpenUtau.
                    Assert.Empty(told);

                    WaitForPhonemes(project);
                    Assert.Contains(0, told);
                    using (var json = JsonDocument.Parse(EmbeddedNotes.PhonemesJson(project))) {
                        Assert.False(json.RootElement.GetProperty("pending").GetBoolean());
                        var notes = json.RootElement.GetProperty("tracks")[0].GetProperty("notes");
                        var la = notes.EnumerateArray().First();
                        Assert.Equal("la", la.GetProperty("lyric").GetString());
                        Assert.NotEqual(0, la.GetProperty("phonemes").GetArrayLength());
                    }
                } finally {
                    EmbeddedHost.Listen(null);
                }
            });
        }

        [Fact]
        public void AnEmptyVoicePartNeedsNoRender() {
            var project = Core.Format.Ustx.Create();
            var part = new UVoicePart { trackNo = 0, Duration = 1920 };
            project.parts.Add(part);
            project.AfterLoad();
            Renderable(project);
            WithPianoRoll(project, part, pianoRoll => {
                var snapshot = Snapshot(project);
                Assert.Equal(0, snapshot.GetProperty("rendering").GetInt32());
                Assert.Equal(0, snapshot.GetProperty("failed").GetInt32());
                Assert.Equal(0, snapshot.GetProperty("parts").GetArrayLength());
            });
        }

        [Fact]
        public void TheMixSnapshotHasTheTracksTheSongAndThePartsStillRendering() {
            var project = Project(out var first, out var second);
            WithPianoRoll(project, first, pianoRoll => {
                DocManager.Inst.StartUndoGroup("test");
                DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(first, first.notes.ElementAt(0), "la"));
                DocManager.Inst.EndUndoGroup();
                DocManager.Inst.FlushValidation();

                var (text, rendering) = EmbeddedMix.Snapshot(project, true);

                using var json = JsonDocument.Parse(text);
                var root = json.RootElement;
                Assert.Equal(2, root.GetProperty("tracks").GetArrayLength());
                Assert.Equal("", root.GetProperty("tracks")[0].GetProperty("singer").GetString());
                // The edited part waits for its phonemes, and a part is listed only once it has audio.
                Assert.InRange(rendering, 1, 3);
                Assert.Equal(rendering, root.GetProperty("rendering").GetInt32());
                Assert.Equal(3 - rendering, root.GetProperty("parts").GetArrayLength());
                Assert.False(root.GetProperty("saved").GetBoolean());
                var song = root.GetProperty("song");
                Assert.Equal(0, song.GetProperty("tempos")[0].GetProperty("position").GetInt32());
                Assert.Equal(120, song.GetProperty("tempos")[0].GetProperty("bpm").GetDouble());
                Assert.Equal(4, song.GetProperty("timeSignatures")[0].GetProperty("beatPerBar").GetInt32());
                Assert.Equal(project.tracks[1].TrackName, song.GetProperty("tracks")[1].GetProperty("name").GetString());
                // Voice parts in track order, then by position: the edited one, the long one, then track 2's.
                var parts = song.GetProperty("parts");
                Assert.Equal(new[] { 0, 19200, 1920 }, parts.EnumerateArray().Select(p => p.GetProperty("position").GetInt32()));
                Assert.Equal(1, parts[2].GetProperty("trackNo").GetInt32());
                Assert.Equal("part at 19200", parts[1].GetProperty("name").GetString());
                // OpenUtau lengthens a part to the beat after its last note.
                Assert.Equal(second.Duration, parts[1].GetProperty("duration").GetInt32());
                Assert.True(second.Duration > 160 * 480);
                var notes = parts[0].GetProperty("notes");
                Assert.Equal(4, notes.GetArrayLength());
                Assert.Equal("la", notes[0].GetProperty("lyric").GetString());
                Assert.Equal("a", notes[1].GetProperty("lyric").GetString());
                Assert.Equal(480, notes[1].GetProperty("position").GetInt32());
                Assert.Equal(480, notes[1].GetProperty("duration").GetInt32());
                Assert.Equal(61, notes[1].GetProperty("tone").GetInt32());

                using var unchanged = JsonDocument.Parse(EmbeddedMix.Snapshot(project, false).json);
                Assert.False(unchanged.RootElement.TryGetProperty("song", out _));
                // The song names a singer by its ID, as the USTX does.
                project.tracks[1].Singer = new TestSinger();
                using var named = JsonDocument.Parse(EmbeddedMix.Snapshot(project, true).json);
                Assert.Equal("test", named.RootElement.GetProperty("song").GetProperty("tracks")[1].GetProperty("singer").GetString());
                // A singer that isn't installed keeps the ID its file named, as loading the file leaves it.
                project.tracks[1].singer = "missing-singer";
                project.tracks[1].Singer = USinger.CreateMissing("missing-singer");
                using var missing = JsonDocument.Parse(EmbeddedMix.Snapshot(project, true).json);
                Assert.Equal("missing-singer",
                    missing.RootElement.GetProperty("song").GetProperty("tracks")[1].GetProperty("singer").GetString());
                Assert.Equal("", missing.RootElement.GetProperty("tracks")[1].GetProperty("singer").GetString());
                Assert.Equal("test", named.RootElement.GetProperty("tracks")[1].GetProperty("singer").GetString());
                Assert.Equal(2, EmbeddedMix.ReadAudio("1", out _));
            });
        }

        [Fact]
        public void AMissingSingersNotesStaySilentInAHost() {
            var project = Project(out var first, out _);
            var preference = Core.Util.Preferences.Default.PlaySineWhenNoSinger;
            try {
                Core.Util.Preferences.Default.PlaySineWhenNoSinger = true;
                EmbeddedHost.KeepSingerlessTracksSilent();
                foreach (var track in project.tracks) track.RendererSettings.Validate(track);
                WithPianoRoll(project, first, pianoRoll => {
                    WaitForPhonemes(project);
                    Assert.Null(project.tracks[0].RendererSettings.Renderer);
                    Assert.Empty(RenderPhrase.FromPart(project, project.tracks[0], first));
                });
            } finally {
                SineRenderer.Disabled = false;
                Core.Util.Preferences.Default.PlaySineWhenNoSinger = preference;
            }
        }

        [Fact]
        public void PartsAFailedRenderLeftAreFailedUntilTheNextPass() {
            var project = Renderable(Project(out var first, out _));
            WithPianoRoll(project, first, pianoRoll => {
                EmbeddedMix.Listen(null);
                var before = RenderAll(project).GetProperty("parts")[0].GetProperty("audioHash").GetString();
                int Count(string name) => Snapshot(project).GetProperty(name).GetInt32();
                var prefs = Core.Util.Preferences.Default;
                bool preRender = prefs.PreRender;
                // No pass starts for the edit, so its part waits as one a failed pass left would.
                prefs.PreRender = false;
                try {
                    ChangeLyric(first, "la");
                    int waiting = Count("rendering");
                    Assert.True(waiting > 0);

                    DocManager.Inst.ExecuteCmd(new ToastNotification("Pianoroll", "Failed to pre-render.", "errors.failed.prerender"));
                    HeadlessUi.Flush();

                    var failed = Snapshot(project);
                    Assert.Equal((0, waiting), (failed.GetProperty("rendering").GetInt32(), failed.GetProperty("failed").GetInt32()));
                    // Still read again while they wait, as a phrase build can land after the failure and tells nothing.
                    Assert.Equal(waiting, EmbeddedMix.Snapshot(project, false).waiting);
                    // The part the pass left keeps its last audio, marked outdated.
                    var left = failed.GetProperty("parts")[0];
                    Assert.Equal(before, left.GetProperty("audioHash").GetString());
                    Assert.True(left.GetProperty("outdated").GetBoolean());
                } finally {
                    prefs.PreRender = preRender;
                }

                DocManager.Inst.ExecuteCmd(new PreRenderNotification());
                HeadlessUi.Flush();

                Assert.Equal(0, Count("failed"));
                var rendered = Rendered(project).GetProperty("parts")[0];
                Assert.NotEqual(before, rendered.GetProperty("audioHash").GetString());
                AssertCurrent(rendered);
            });
        }

        [Fact]
        public void AnEditedPartIsOutdatedUntilItRendersAgain() {
            var project = Renderable(Project(out var first, out _));
            WithPianoRoll(project, first, pianoRoll => {
                EmbeddedMix.Listen(null);
                var parts = RenderAll(project).GetProperty("parts");
                Assert.Equal(3, parts.GetArrayLength());
                Assert.All(parts.EnumerateArray(), AssertCurrent);
                var before = parts[0].GetProperty("audioHash").GetString();

                ChangeLyric(first, "la");

                // Only the edited part is outdated, and it keeps its last audio until the new audio is in.
                parts = Snapshot(project).GetProperty("parts");
                Assert.Equal(3, parts.GetArrayLength());
                Assert.Equal(before, parts[0].GetProperty("audioHash").GetString());
                Assert.True(parts[0].GetProperty("outdated").GetBoolean());
                AssertCurrent(parts[1]);
                AssertCurrent(parts[2]);

                var rendered = Rendered(project).GetProperty("parts")[0];
                Assert.NotEqual(before, rendered.GetProperty("audioHash").GetString());
                AssertCurrent(rendered);
            });
        }

        [Fact]
        public void AnEditUndoneBeforeItRendersLeavesThePartCurrentWithTheSameAudio() {
            var project = Renderable(Project(out var first, out _));
            WithPianoRoll(project, first, pianoRoll => {
                EmbeddedMix.Listen(null);
                var before = RenderAll(project).GetProperty("parts")[0].GetProperty("audioHash").GetString();

                ChangeLyric(first, "la");
                var outdated = Snapshot(project).GetProperty("parts")[0];
                Assert.Equal(before, outdated.GetProperty("audioHash").GetString());
                Assert.True(outdated.GetProperty("outdated").GetBoolean());
                DocManager.Inst.Undo();

                // The part names the same audio as it did while outdated, and its entry still changes, so a snapshot
                // that differs from the last one sent tells the application the part is current again.
                var current = Rendered(project).GetProperty("parts")[0];
                Assert.Equal(before, current.GetProperty("audioHash").GetString());
                AssertCurrent(current);
                Assert.NotEqual(outdated.GetRawText(), current.GetRawText());
            });
        }

        // Notes each phonemizer result in a log, between the listener's calls.
        sealed class PhonemesArrive : ICmdSubscriber {
            public readonly List<string> log;
            public PhonemesArrive(List<string> log) {
                this.log = log;
            }
            public void OnNext(UCommand cmd, bool isUndo) {
                if (cmd is PhonemizedNotification) {
                    log.Add("phonemes");
                }
            }
        }

        [Fact]
        public void AppIsToldOnceOfABurstOfChanges() {
            var project = Project(out var first, out _);
            var log = new List<string>();
            var arrive = new PhonemesArrive(log);
            WithPianoRoll(project, first, pianoRoll => {
                try {
                    WaitForPhonemes(project);
                    EmbeddedHost.Listen(change => log.Add($"told {change}"));
                    DocManager.Inst.AddSubscriber(arrive);
                    DocManager.Inst.StartUndoGroup("test");
                    foreach (var note in first.notes) {
                        DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(first, note, "o"));
                    }
                    DocManager.Inst.EndUndoGroup();
                    Assert.Empty(log);
                    WaitForPhonemes(project);

                    // The burst is told once. Phonemes for it may arrive before or after, and are told again
                    // unless they arrive while a telling is waiting.
                    var told = Enumerable.Range(0, log.Count).Where(i => log[i] == "told 0").ToList();
                    Assert.NotEmpty(told);
                    // The edit is told once too, and phonemes arriving are no edit.
                    Assert.Single(log, entry => entry == "told 1");
                    for (int k = 1; k < told.Count; ++k) {
                        Assert.Contains("phonemes", log.GetRange(told[k - 1] + 1, told[k] - told[k - 1] - 1));
                    }

                    EmbeddedHost.Listen(null);
                    log.Clear();
                    DocManager.Inst.StartUndoGroup("test");
                    DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(first, first.notes.ElementAt(0), "u"));
                    DocManager.Inst.EndUndoGroup();
                    WaitForPhonemes(project);
                    Assert.DoesNotContain(log, entry => entry.StartsWith("told"));
                } finally {
                    EmbeddedHost.Listen(null);
                    DocManager.Inst.RemoveSubscriber(arrive);
                }
            });
        }

        // Notes each part whose phonemes arrive though the open project doesn't have it.
        sealed class ForeignPhonemes : ICmdSubscriber {
            public readonly List<UPart> parts = new();
            public void OnNext(UCommand cmd, bool isUndo) {
                if (cmd is PhonemizedNotification phonemized && !DocManager.Inst.Project.parts.Contains(phonemized.part)) {
                    parts.Add(phonemized.part);
                }
            }
        }

        [Fact]
        public void ImportSendsTheOpenProjectNoPhonemes() {
            // Importers validate the project they read, and OpenUtau's phonemizer answers through the open project.
            // Answers for an import's parts would start a render and tell the app of changes it doesn't have.
            const string svp = "{\"version\":197,\"time\":{\"meter\":[{\"index\":0,\"numerator\":4,\"denominator\":4}]," +
                "\"tempo\":[{\"position\":0,\"bpm\":120.0}]},\"tracks\":[{\"name\":\"Lead\",\"mainGroup\":{" +
                "\"uuid\":\"lead\",\"name\":\"main\",\"notes\":[" +
                "{\"onset\":0,\"duration\":705600000,\"lyrics\":\"la\",\"pitch\":64}," +
                "{\"onset\":705600000,\"duration\":705600000,\"lyrics\":\"la\",\"pitch\":62}]}," +
                "\"mainRef\":{\"groupID\":\"lead\",\"blickOffset\":0,\"database\":{\"name\":\"Kevin\"}," +
                "\"voice\":{\"mouthOpening\":0}}}]}";
            var project = Project(out var first, out _);
            var foreign = new ForeignPhonemes();
            var folder = Path.Combine(Path.GetTempPath(), "OpenUtauEmbeddedImportTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            WithPianoRoll(project, first, pianoRoll => {
                try {
                    WaitForPhonemes(project);
                    DocManager.Inst.AddSubscriber(foreign);
                    var source = Path.Combine(folder, "song.svp");
                    File.WriteAllText(source, svp);
                    EmbeddedHost.Import(source, Path.Combine(folder, "song.ustx"));
                    Assert.True(File.Exists(Path.Combine(folder, "song.ustx")));

                    // The phonemizer takes requests in order, and answers a batch of them at once, so answers for the
                    // import arrive by the time an edit made after it has its phonemes, or straight after.
                    ChangeLyric(first, "o");
                    WaitForPhonemes(project);
                    for (int i = 0; i < 20; ++i) {
                        Thread.Sleep(10);
                        HeadlessUi.Flush();
                    }
                    Assert.Empty(foreign.parts);
                } finally {
                    DocManager.Inst.RemoveSubscriber(foreign);
                    Directory.Delete(folder, recursive: true);
                }
            });
        }

        // Runs the test on the piano roll of Project's two tracks, named Lead and Harmony at 96 bpm, with a folder of
        // its own.
        static void WithTracks(Action<UProject, UVoicePart, string> test) {
            var project = Project(out var first, out _);
            project.tempos[0].bpm = 96;
            project.tracks[0].TrackName = "Lead";
            project.tracks[1].TrackName = "Harmony";
            var folder = Path.Combine(Path.GetTempPath(), "OpenUtauEmbeddedTrackTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            WithPianoRoll(project, first, _ => {
                try {
                    test(project, first, folder);
                } finally {
                    Directory.Delete(folder, recursive: true);
                }
            });
        }

        static IEnumerable<(int position, int notes)> PartsOf(UProject project, int trackNo) =>
            project.parts.OfType<UVoicePart>().Where(p => p.trackNo == trackNo)
                .OrderBy(p => p.position).Select(p => (p.position, p.notes.Count));

        [Fact]
        public void AddedTracksFollowTheOthersAndOneUndoTakesThemAway() => WithTracks((project, _, folder) => {
            var copy = Core.Format.Ustx.Create();
            AddPart(copy, 0, 960, 3);
            copy.AfterLoad();
            copy.tracks[0].Singer = USinger.CreateMissing("test");
            var source = Path.Combine(folder, "copy.ustx");
            Assert.True(Core.Format.Ustx.Save(source, copy));

            var added = EmbeddedHost.AddTracks(source, "Lead 2");
            Assert.Same(project.tracks[2], added);
            Assert.Equal(new[] { "Lead", "Harmony", "Lead 2" }, project.tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { (960, 3) }, PartsOf(project, 2));
            Assert.Equal(96, project.tempos[0].bpm);
            WaitForPhonemes(project);

            DocManager.Inst.Undo();
            Assert.Equal(new[] { "Lead", "Harmony" }, project.tracks.Select(t => t.TrackName));
            Assert.Empty(PartsOf(project, 2));
            DocManager.Inst.Redo();
            Assert.Equal(new[] { "Lead", "Harmony", "Lead 2" }, project.tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { (960, 3) }, PartsOf(project, 2));
        });

        // A SynthV copy's vocal modes come in as curves of their own, such as Whisper, which a DiffSinger singer sings
        // only once they are copied onto one of its voice colors. Adding the copy offers that, as opening it does.
        [Fact]
        public void AnAddedTrackOffersToMapItsVocalModes() => WithTracks((project, _, folder) => {
            var singer = new ColoredSinger();
            var singers = SingerManager.Inst.Singers;
            singers[singer.Id] = singer;
            var remap = new EmbeddedHost.RemapVoiceColors();
            DocManager.Inst.AddSubscriber(remap);
            try {
                var copy = Core.Format.Ustx.Create();
                var part = AddPart(copy, 0, 960, 3);
                var whisper = new UExpressionDescriptor("Whisper", "whp", 0, 100, 0) { type = UExpressionType.Curve };
                copy.RegisterExpression(whisper);
                var curve = new UCurve(whisper);
                curve.xs.AddRange(new[] { 960, 1440 });
                curve.ys.AddRange(new[] { 20, 60 });
                part.curves.Add(curve);
                copy.AfterLoad();
                copy.tracks[0].Singer = singer;
                var source = Path.Combine(folder, "copy.ustx");
                Assert.True(Core.Format.Ustx.Save(source, copy));

                EmbeddedHost.AddTracks(source, "Lead 2");
                HeadlessUi.Flush();
                var dialog = OpenMapping(EmbeddedHost.DialogOwner());
                // Map "Whisper" onto "breathy", the singer's second color, whose curve is cl02.
                Assert.IsType<VoiceColorMappingViewModel>(dialog.DataContext).ColorMappings[1].SelectedIndex = 1;
                Accept(dialog);

                var added = Assert.Single(project.parts.OfType<UVoicePart>(), p => p.trackNo == 2);
                Assert.Equal(40, Assert.Single(added.curves, c => c.abbr == "cl02").Sample(1200));
            } finally {
                DocManager.Inst.RemoveSubscriber(remap);
                singers.Remove(singer.Id);
            }
        });

        [Fact]
        public void ATrackTheProjectOpenedWithIsRemovedByItsNumber() => WithTracks((project, _, folder) => {
            var removed = Path.Combine(folder, "harmony.ustx");
            var track = EmbeddedHost.SaveAndRemoveNumbered(1, removed);
            Assert.Equal("Harmony", track?.TrackName);
            Assert.Equal(new[] { "Lead" }, project.tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { "Harmony" }, Core.Format.Ustx.Read(removed).tracks.Select(t => t.TrackName));
        });

        [Theory]
        [InlineData(-1)]
        [InlineData(2)]
        public void ANumberWithNoTrackRemovesNothing(int number) => WithTracks((project, _, folder) => {
            var removed = Path.Combine(folder, "none.ustx");
            Assert.Null(EmbeddedHost.SaveAndRemoveNumbered(number, removed));
            Assert.Equal(new[] { "Lead", "Harmony" }, project.tracks.Select(t => t.TrackName));
            Assert.False(File.Exists(removed));
        });

        [Fact]
        public void ARemovedTrackIsSavedAloneAndAddsBackAsItWas() => WithTracks((project, first, folder) => {
            var removed = Path.Combine(folder, "lead.ustx");
            EmbeddedHost.SaveAndRemove(project.tracks[0], removed);
            Assert.Equal(new[] { "Harmony" }, project.tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { (1920, 8) }, PartsOf(project, 0));
            Assert.DoesNotContain(first, project.parts);

            var alone = Core.Format.Ustx.Read(removed);
            Assert.Equal(new[] { "Lead" }, alone.tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { (0, 4), (19200, 160) },
                alone.voiceParts.OrderBy(p => p.position).Select(p => (p.position, p.notes.Count)));
            Assert.All(alone.voiceParts, p => Assert.Equal(0, p.trackNo));
            Assert.Equal(96, alone.tempos[0].bpm);

            DocManager.Inst.Undo();
            Assert.Equal(new[] { "Lead", "Harmony" }, project.tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { (0, 4), (19200, 160) }, PartsOf(project, 0));
            Assert.Equal(new[] { (1920, 8) }, PartsOf(project, 1));

            DocManager.Inst.Redo();
            EmbeddedHost.AddTracks(removed, "Lead");
            Assert.Equal(new[] { "Harmony", "Lead" }, project.tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { (0, 4), (19200, 160) }, PartsOf(project, 1));
        });

        // Saves a one-track copy of the project's second track as a USTX in the folder, and gives its path.
        static string HarmonyCopy(string folder) {
            var source = Path.Combine(folder, "harmony.ustx");
            var copy = Core.Format.Ustx.Create();
            AddPart(copy, 0, 960, 3);
            copy.AfterLoad();
            Assert.True(Core.Format.Ustx.Save(source, copy));
            return source;
        }

        [Fact]
        public void AnAddedTrackTakesTheNameNumberedWhenATrackHasIt() => WithTracks((project, _, folder) => {
            var source = HarmonyCopy(folder);
            Assert.Equal("Lead 2", EmbeddedHost.AddTracks(source, "Lead").TrackName);
            Assert.Equal("Lead 3", EmbeddedHost.AddTracks(source, "Lead").TrackName);
            Assert.Equal("Verse", EmbeddedHost.AddTracks(source, "Verse").TrackName);
        });

        [Fact]
        public void ATrackPutBackKeepsItsNameWhenATrackHasIt() => WithTracks((project, _, folder) => {
            Assert.Equal("Lead", EmbeddedHost.AddTracksNamed(HarmonyCopy(folder), "Lead").TrackName);
            Assert.Equal(2, project.tracks.Count(t => t.TrackName == "Lead"));
        });

        // The application waits for a snapshot taken after it changes a track, and this one reads as the last one did.
        [Fact]
        public void ASnapshotFollowsATrackPutBackAsItWas() => WithTracks((project, _, folder) => {
            var ready = typeof(EmbeddedHost).GetField("ready", BindingFlags.NonPublic | BindingFlags.Static)!;
            var told = new List<string>();
            bool Heard(int count) {
                var until = DateTime.UtcNow.AddSeconds(2);
                while (told.Count < count && DateTime.UtcNow < until) {
                    HeadlessUi.Flush();
                    Thread.Sleep(10);
                }
                return told.Count >= count;
            }
            // With nothing to render, no snapshot comes for a render, and the track put back reads the same.
            DocManager.Inst.StartUndoGroup("test");
            foreach (var part in project.parts.ToList()) {
                DocManager.Inst.ExecuteCmd(new RemovePartCommand(project, part));
            }
            DocManager.Inst.EndUndoGroup();
            ready.SetValue(null, true);
            try {
                EmbeddedMix.Listen(told.Add);
                Assert.True(Heard(1));
                // Once the wait between songs is over the next snapshot is posted, not left to a timer, which only a main loop runs.
                Thread.Sleep(150);

                var path = Path.Combine(folder, "harmony.ustx");
                Assert.NotNull(EmbeddedHost.SaveAndRemoveNumbered(1, path));
                EmbeddedHost.AddTracksNamed(path, "Harmony");

                Assert.True(Heard(2));
                Assert.Equal(told[0], told[1]);
            } finally {
                EmbeddedMix.Listen(null);
                ready.SetValue(null, false);
            }
        });

        // The application removes an added track by its ID, so a rename doesn't lose it, and a track that takes its
        // old name isn't taken for it.
        [Fact]
        public void ATrackKeepsItsIdThroughARenameAndOpenUtausUndo() => WithTracks((project, _, folder) => {
            var added = EmbeddedHost.AddTracks(HarmonyCopy(folder), "Lead 2");
            int id = EmbeddedHost.IdOf(added);
            DocManager.Inst.StartUndoGroup("test");
            DocManager.Inst.ExecuteCmd(new RenameTrackCommand(project, added, "Verse"));
            DocManager.Inst.ExecuteCmd(new RenameTrackCommand(project, project.tracks[1], "Lead 2"));
            DocManager.Inst.EndUndoGroup();
            Assert.Same(added, EmbeddedHost.TrackWithId(id));
            Assert.NotEqual(id, EmbeddedHost.IdOf(project.tracks[1]));

            EmbeddedHost.SaveAndRemove(added, Path.Combine(folder, "verse.ustx"));
            Assert.Null(EmbeddedHost.TrackWithId(id));
            DocManager.Inst.Undo();
            Assert.Same(added, EmbeddedHost.TrackWithId(id));
            Assert.Equal("Verse", added.TrackName);
        });

        // The projects OpenUtau opens, by file.
        sealed class Opened : ICmdSubscriber {
            public readonly List<string> files = new();
            public void OnNext(UCommand cmd, bool isUndo) {
                if (cmd is LoadProjectNotification load) {
                    files.Add(load.project.FilePath ?? "");
                }
            }
        }

        // Opens projects as OpenProject does once OpenUtau is ready, then waits for the last open and a little after.
        static void OpenAndWait(params string[] files) {
            foreach (var file in files) {
                EmbeddedHost.Open(file);
            }
            var clock = Stopwatch.StartNew();
            while (EmbeddedHost.Opening) {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "The project didn't open");
                Thread.Sleep(10);
                HeadlessUi.Flush();
            }
            // An open the last one replaced would install itself about now.
            for (int i = 0; i < 20; ++i) {
                Thread.Sleep(10);
                HeadlessUi.Flush();
            }
        }

        static void WithOpening(Action<string, Opened> test) => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            DocManager.Inst.RequestFrame = null;
            var folder = Path.Combine(Path.GetTempPath(), "OpenUtauEmbeddedOpenTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var opened = new Opened();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
            DocManager.Inst.AddSubscriber(opened);
            try {
                test(folder, opened);
            } finally {
                DocManager.Inst.RemoveSubscriber(opened);
                HeadlessUi.Errors.Clear();
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Flush();
                Directory.Delete(folder, recursive: true);
            }
        });

        static string Saved(string folder, string name) {
            var path = Path.Combine(folder, name);
            var project = Project(out _, out _);
            project.name = name;
            Assert.True(Core.Format.Ustx.Save(path, project));
            return path;
        }

        [Fact]
        public void AProjectOpensAfterTheCallWithTheOldOneOpenUntilThen() => WithOpening((folder, opened) => {
            var path = Saved(folder, "song.ustx");
            var before = DocManager.Inst.Project;

            EmbeddedHost.Open(path);
            Assert.True(EmbeddedHost.Opening);
            Assert.Same(before, DocManager.Inst.Project);
            Assert.Empty(opened.files);

            OpenAndWait();
            Assert.Equal(new[] { path }, opened.files);
            Assert.Equal(path, DocManager.Inst.Project.FilePath);
            Assert.Equal(3, DocManager.Inst.Project.parts.Count);
            Assert.Null(EmbeddedHost.Unopened);
        });

        [Fact]
        public void ACopyKeepsUnsavedChangesAndOpensAsItsProjectWithThemUnsaved() => WithOpening((folder, opened) => {
            var path = Saved(folder, "song.ustx");
            OpenAndWait(path);
            var saved = File.ReadAllText(path);
            var project = DocManager.Inst.Project;
            DocManager.Inst.StartUndoGroup("test");
            DocManager.Inst.ExecuteCmd(new RenameTrackCommand(project, project.tracks[0], "Edited"));
            DocManager.Inst.EndUndoGroup();
            var copy = Path.Combine(folder, "recovery.ustx");

            EmbeddedHost.WriteCopy(copy);
            Assert.False(DocManager.Inst.ChangesSaved);
            Assert.Equal(path, project.FilePath);
            Assert.Equal(saved, File.ReadAllText(path));
            Assert.Equal(new[] { "recovery.ustx", "song.ustx" }, Directory.GetFiles(folder).Select(Path.GetFileName).Order());

            EmbeddedHost.Open(path, copy);
            OpenAndWait();
            Assert.Equal(new[] { path, path }, opened.files);
            Assert.Equal(path, DocManager.Inst.Project.FilePath);
            Assert.Equal("Edited", DocManager.Inst.Project.tracks[0].TrackName);
            Assert.Equal(3, DocManager.Inst.Project.parts.Count);
            Assert.False(DocManager.Inst.ChangesSaved);
            Assert.Equal(saved, File.ReadAllText(path));

            // The project opened as saved has no changes.
            OpenAndWait(path);
            Assert.NotEqual("Edited", DocManager.Inst.Project.tracks[0].TrackName);
            Assert.True(DocManager.Inst.ChangesSaved);

            EmbeddedHost.Open(path, copy);
            OpenAndWait();
            Assert.True(EmbeddedHost.Save());
            Assert.True(DocManager.Inst.ChangesSaved);
            OpenAndWait(path);
            Assert.Equal("Edited", DocManager.Inst.Project.tracks[0].TrackName);
        });

        // The application's Save As writes the project for its new place, saves the session that names it, and only then
        // moves the project there, so a session it couldn't save leaves the project where it was.
        [Fact]
        public void AProjectMovesToTheFileWrittenForItWithItsUndoAndLeavesTheOldFile() => WithOpening((folder, opened) => {
            var path = Saved(folder, "song.ustx");
            OpenAndWait(path);
            var saved = File.ReadAllText(path);
            var project = DocManager.Inst.Project;
            var wave = new UWavePart { FilePath = Path.Combine(folder, "take.wav"), name = "take", trackNo = 0 };
            DocManager.Inst.StartUndoGroup("test");
            DocManager.Inst.ExecuteCmd(new AddPartCommand(project, wave));
            DocManager.Inst.ExecuteCmd(new RenameTrackCommand(project, project.tracks[0], "Edited"));
            DocManager.Inst.EndUndoGroup();
            var media = Directory.CreateDirectory(Path.Combine(folder, "new.media")).FullName;
            var own = Path.Combine(media, "new.ustx");

            EmbeddedHost.WriteAs(own);
            Assert.Equal(path, project.FilePath);
            Assert.False(DocManager.Inst.ChangesSaved);
            Assert.Contains("../take.wav", File.ReadAllText(own).Replace('\\', '/'));

            EmbeddedHost.Move(own);
            Assert.Same(project, DocManager.Inst.Project);
            Assert.Equal(new[] { path }, opened.files);
            Assert.Equal(own, project.FilePath);
            Assert.True(DocManager.Inst.ChangesSaved);
            Assert.Equal(saved, File.ReadAllText(path));

            DocManager.Inst.Undo();
            Assert.NotEqual("Edited", project.tracks[0].TrackName);
            Assert.False(DocManager.Inst.ChangesSaved);
            DocManager.Inst.Redo();
            Assert.True(DocManager.Inst.ChangesSaved);
            DocManager.Inst.StartUndoGroup("test");
            DocManager.Inst.ExecuteCmd(new RenameTrackCommand(project, project.tracks[0], "Later"));
            DocManager.Inst.EndUndoGroup();
            Assert.True(EmbeddedHost.Save());
            Assert.Contains("Later", File.ReadAllText(own));
            Assert.Equal(saved, File.ReadAllText(path));
        });

        [Fact]
        public void AProjectDoesntMoveToAFileThatIsntThere() => WithOpening((folder, opened) => {
            var path = Saved(folder, "song.ustx");
            OpenAndWait(path);
            Assert.Throws<FileNotFoundException>(() => EmbeddedHost.Move(Path.Combine(folder, "missing.ustx")));
            Assert.Equal(path, DocManager.Inst.Project.FilePath);
        });

        // The empty project in its place would take the new file's name with none of the notes.
        [Fact]
        public void AProjectThatCouldntBeReadIsNeitherWrittenElsewhereNorMoved() => WithOpening((folder, opened) => {
            var path = Path.Combine(folder, "broken.ustx");
            File.WriteAllText(path, "ustx_version: 0.10\ntracks: [{track_name: \"unclosed\"\n");
            HeadlessUi.Errors.Clear();
            OpenAndWait(path);
            Assert.Equal(path, EmbeddedHost.Unopened);

            var own = Path.Combine(folder, "own.ustx");
            Assert.Throws<InvalidOperationException>(() => EmbeddedHost.WriteAs(own));
            Assert.False(File.Exists(own));
            File.WriteAllText(own, "another file");
            Assert.Throws<InvalidOperationException>(() => EmbeddedHost.Move(own));
            Assert.Equal("", DocManager.Inst.Project.FilePath);
            Assert.Equal("another file", File.ReadAllText(own));
            HeadlessUi.Errors.Clear();
        });

        [Fact]
        public void ACopyThatCantBeReadLeavesAnEmptyProjectNamingTheCopy() => WithOpening((folder, opened) => {
            var path = Saved(folder, "song.ustx");
            var copy = Path.Combine(folder, "missing.ustx");
            HeadlessUi.Errors.Clear();

            EmbeddedHost.Open(path, copy);
            OpenAndWait();
            Assert.Equal(copy, EmbeddedHost.Unopened);
            Assert.Equal(new[] { "" }, opened.files);
            Assert.True(DocManager.Inst.ChangesSaved);
        });

        [Fact]
        public void EachEditUndoAndRedoIsToldButNotASave() => WithOpening((folder, opened) => {
            OpenAndWait(Saved(folder, "song.ustx"));
            var told = new List<int>();
            EmbeddedHost.Listen(told.Add);
            try {
                var project = DocManager.Inst.Project;
                DocManager.Inst.StartUndoGroup("test");
                DocManager.Inst.ExecuteCmd(new RenameTrackCommand(project, project.tracks[0], "One"));
                DocManager.Inst.ExecuteCmd(new RenameTrackCommand(project, project.tracks[0], "Two"));
                DocManager.Inst.EndUndoGroup();
                HeadlessUi.Flush();
                Assert.Equal(1, told.Count(change => change == 1));
                DocManager.Inst.Undo();
                HeadlessUi.Flush();
                Assert.Equal(2, told.Count(change => change == 1));
                DocManager.Inst.Redo();
                HeadlessUi.Flush();
                Assert.Equal(3, told.Count(change => change == 1));

                told.Clear();
                Assert.True(EmbeddedHost.Save());
                EmbeddedHost.WriteCopy(Path.Combine(folder, "copy.ustx"));
                HeadlessUi.Flush();
                Assert.DoesNotContain(1, told);
            } finally {
                EmbeddedHost.Listen(null);
            }
        });

        [Fact]
        public void OnlyTheLastOfTwoOpensOpens() => WithOpening((folder, opened) => {
            var first = Saved(folder, "first.ustx");
            var second = Saved(folder, "second.ustx");

            OpenAndWait(first, second);
            Assert.Equal(new[] { second }, opened.files);
        });

        [Fact]
        public void AProjectThatCantBeReadLeavesAnEmptyOneNamedUnopened() => WithOpening((folder, opened) => {
            var path = Path.Combine(folder, "broken.ustx");
            File.WriteAllText(path, "ustx_version: 0.10\ntracks: [{track_name: \"unclosed\"\n");
            HeadlessUi.Errors.Clear();

            OpenAndWait(path);
            Assert.Equal(path, EmbeddedHost.Unopened);
            Assert.Equal(new[] { "" }, opened.files);
            Assert.Empty(DocManager.Inst.Project.parts);
            Assert.Contains(HeadlessUi.Errors.Snapshot(), error => error.Contains(path));
            using var snapshot = JsonDocument.Parse(EmbeddedMix.Snapshot(DocManager.Inst.Project, false).json);
            Assert.Equal(path, snapshot.RootElement.GetProperty("unopened").GetString());

            OpenAndWait(Saved(folder, "song.ustx"));
            Assert.Null(EmbeddedHost.Unopened);
            using var next = JsonDocument.Parse(EmbeddedMix.Snapshot(DocManager.Inst.Project, false).json);
            Assert.False(next.RootElement.TryGetProperty("unopened", out _));
        });

        [Fact]
        public void AnOpenThatIsntAUstxReplacesOneStillReadingAndRunsTheWaitingView() => WithOpening((folder, opened) => {
            int shown = 0;
            EmbeddedHost.Open(Saved(folder, "song.ustx"));
            Assert.True(EmbeddedHost.ShowWhenUsable(() => {
                shown++;
                return true;
            }));
            Assert.Equal(0, shown);

            var path = Path.Combine(folder, "notes.txt");
            File.WriteAllText(path, "not a project");
            HeadlessUi.Errors.Clear();
            EmbeddedHost.Open(path);
            Assert.False(EmbeddedHost.Opening);
            Assert.Equal(1, shown);
            Assert.Equal(path, EmbeddedHost.Unopened);
            Assert.Equal(new[] { "" }, opened.files);

            // The USTX read finishes later and leaves the project as the later open left it.
            OpenAndWait();
            Assert.Equal(new[] { "" }, opened.files);
            Assert.Equal(path, EmbeddedHost.Unopened);
        });

        [Fact]
        public void SaveIsFalseWhenOpenUtauCouldntWriteTheFile() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var directory = Path.Combine(Path.GetTempPath(), "OpenUtauEmbeddedSaveTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "song.ustx");
            try {
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                DocManager.Inst.ExecuteCmd(new SaveProjectNotification(path));
                var project = DocManager.Inst.Project;
                DocManager.Inst.StartUndoGroup();
                DocManager.Inst.ExecuteCmd(new RenameTrackCommand(project, project.tracks[0], "Renamed"));
                DocManager.Inst.EndUndoGroup();
                File.SetAttributes(path, FileAttributes.ReadOnly);
                HeadlessUi.Errors.Clear();

                // SaveProject, which the app calls, reports this to the app as an error.
                Assert.False(EmbeddedHost.Save());
                Assert.False(DocManager.Inst.ChangesSaved);
                Assert.Equal(path, project.FilePath);
                // The project has still been saved to its file before.
                Assert.True(project.Saved);
                Assert.Contains(HeadlessUi.Errors.Snapshot(), error => error.Contains(path));

                File.SetAttributes(path, FileAttributes.Normal);
                Assert.True(EmbeddedHost.Save());
                Assert.True(DocManager.Inst.ChangesSaved);
            } finally {
                HeadlessUi.Errors.Clear();
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                if (File.Exists(path)) {
                    File.SetAttributes(path, FileAttributes.Normal);
                }
                Directory.Delete(directory, recursive: true);
            }
        });

        [Fact]
        public void DialogOwnerShowsOnlyWhileItOwnsAWindow() => HeadlessUi.Run(() => {
            var owner = EmbeddedHost.DialogOwner();
            Assert.True(owner.IsVisible);
            // Asked for but used for no window, as when a dialog decides not to open.
            HeadlessUi.Flush();
            Assert.False(owner.IsVisible);

            for (int i = 0; i < 2; ++i) {
                Assert.Same(owner, EmbeddedHost.DialogOwner());
                var dialog = new Window { Width = 300, Height = 200 };
                _ = dialog.ShowDialog(owner);
                HeadlessUi.Flush();
                Assert.True(owner.IsVisible);
                Assert.True(dialog.IsVisible);
                dialog.Close();
                HeadlessUi.Flush();
                Assert.False(owner.IsVisible);
            }

            // A window that isn't modal, as the expressions dialog is, keeps it until it closes too.
            var expressions = new Window { Width = 300, Height = 200 };
            expressions.Show(EmbeddedHost.DialogOwner());
            HeadlessUi.Flush();
            Assert.True(owner.IsVisible);
            expressions.Close();
            HeadlessUi.Flush();
            Assert.False(owner.IsVisible);
        });

        // A track whose notes were written for two voice colors, and whose singer now has three others, as after a
        // singer change in the track bar. The standalone OpenUtau's main window asks how to map them; the embedded
        // host has no main window, so it asks itself, over the piano roll.
        [Fact]
        public void ASingerWithOtherVoiceColorsAsksHowToMapThem() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Core.Format.Ustx.Create();
            AddPart(project, 0, 0, 2);
            project.AfterLoad();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            var track = project.tracks[0];
            track.Singer = new TestSinger();
            track.VoiceColorNames = new[] { "soft", "strong" };
            track.VoiceColorExp = new UExpressionDescriptor("voice color", Core.Format.Ustx.CLR, false, new[] { "airy", "bright", "dark" });
            var remap = new EmbeddedHost.RemapVoiceColors();
            DocManager.Inst.AddSubscriber(remap);
            var owner = EmbeddedHost.DialogOwner();
            try {
                DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(track.TrackNo, true));
                HeadlessUi.Flush();
                var dialog = Assert.Single(owner.OwnedWindows.OfType<App.Views.VoiceColorMappingDialog>());
                var mapping = Assert.IsType<VoiceColorMappingViewModel>(dialog.DataContext);
                // The first color is the default one.
                Assert.Equal(new[] { "(Default)", "strong" }, mapping.ColorMappings.Select(m => m.Name));
                dialog.Close();
                HeadlessUi.Flush();
                Assert.False(owner.IsVisible);
            } finally {
                DocManager.Inst.RemoveSubscriber(remap);
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Flush();
            }
        });

        // The application can replace the project while a remap dialog is open, since DialogOwner blocks nothing. The
        // dialog closes, and accepting it late, as its OK button would have, leaves the new project as it was.
        [Fact]
        public void ReplacingTheProjectDismissesAPendingRemap() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Core.Format.Ustx.Create();
            var part = AddPart(project, 0, 0, 2);
            project.AfterLoad();
            var track = project.tracks[0];
            track.Singer = new TestSinger();
            project.ValidateFull();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            WaitForPhonemes(project);
            // The first phoneme sings the old second color, "strong".
            var phoneme = part.phonemes.First();
            phoneme.SetExpression(project, track, Core.Format.Ustx.CLR, 1);
            track.VoiceColorNames = new[] { "soft", "strong" };
            track.VoiceColorExp = new UExpressionDescriptor("voice color", Core.Format.Ustx.CLR, false, new[] { "airy", "bright", "dark" });
            var remap = new EmbeddedHost.RemapVoiceColors();
            DocManager.Inst.AddSubscriber(remap);
            var owner = EmbeddedHost.DialogOwner();
            try {
                DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(track.TrackNo, true));
                HeadlessUi.Flush();
                var dialog = Assert.Single(owner.OwnedWindows.OfType<App.Views.VoiceColorMappingDialog>());
                // Map "strong" onto "dark".
                Assert.IsType<VoiceColorMappingViewModel>(dialog.DataContext).ColorMappings[1].SelectedIndex = 2;

                var replacement = Core.Format.Ustx.Create();
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(replacement));
                HeadlessUi.Flush();
                Assert.False(dialog.IsVisible);
                Assert.Empty(owner.OwnedWindows.OfType<App.Views.VoiceColorMappingDialog>());

                dialog.onFinish?.Invoke();
                HeadlessUi.Flush();
                Assert.Same(replacement, DocManager.Inst.Project);
                Assert.True(DocManager.Inst.ChangesSaved);
                Assert.Equal(1, phoneme.GetExpression(project, track, Core.Format.Ustx.CLR).Item1);
            } finally {
                DocManager.Inst.RemoveSubscriber(remap);
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Flush();
            }
        });

        // A DiffSinger singer with a default subbank and a "breathy" one.
        sealed class ColoredSinger : USinger {
            public ColoredSinger() {
                found = true;
                loaded = true;
            }
            public override string Id => "colored";
            public override string Name => "colored";
            public override USingerType SingerType => USingerType.DiffSinger;
            public override IList<USubbank> Subbanks { get; } = new List<USubbank> {
                new USubbank(new Classic.Subbank { Color = "" }),
                new USubbank(new Classic.Subbank { Color = "breathy" }),
            };
        }

        // Opening a project checks every track. When the application replaces the project while that check waits on
        // a dialog, the check stops: it must not go on to ask about the replacement's imported vocal modes with the
        // old track's singer, and add its color curves to the replacement.
        [Fact]
        public void ReplacingTheProjectStopsTheRemapOfEveryTrack() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Core.Format.Ustx.Create();
            AddPart(project, 0, 0, 2);
            project.AfterLoad();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            var track = project.tracks[0];
            track.Singer = new ColoredSinger();
            track.VoiceColorNames = new[] { "soft", "strong" };
            track.VoiceColorExp = new UExpressionDescriptor("voice color", Core.Format.Ustx.CLR, false, new[] { "", "breathy" });
            var remap = new EmbeddedHost.RemapVoiceColors();
            DocManager.Inst.AddSubscriber(remap);
            var owner = EmbeddedHost.DialogOwner();
            try {
                DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(-1, true));
                HeadlessUi.Flush();
                Assert.Single(owner.OwnedWindows.OfType<App.Views.VoiceColorMappingDialog>());

                // The replacement has an imported "Whisper" vocal mode on its first track.
                var replacement = Core.Format.Ustx.Create();
                var part = AddPart(replacement, 0, 0, 2);
                var whisper = new UExpressionDescriptor("Whisper", "whp", 0, 100, 0) { type = UExpressionType.Curve };
                replacement.RegisterExpression(whisper);
                var curve = new UCurve(whisper);
                curve.xs.AddRange(new[] { 0, 480 });
                curve.ys.AddRange(new[] { 0, 50 });
                part.curves.Add(curve);
                replacement.AfterLoad();
                // As a project opened from its file is.
                replacement.Saved = true;
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(replacement));
                HeadlessUi.Flush();

                Assert.Empty(owner.OwnedWindows.OfType<App.Views.VoiceColorMappingDialog>());
                Assert.DoesNotContain(part.curves, c => c.abbr.StartsWith("cl"));
                Assert.True(DocManager.Inst.ChangesSaved);
            } finally {
                DocManager.Inst.RemoveSubscriber(remap);
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Flush();
            }
        });

        // A loaded project whose first phoneme sings the second of two old colors, "strong", on a track whose singer
        // now has three others.
        static UProject ColoredProject(out UTrack track, out UVoicePart part, out UPhoneme phoneme) {
            // PlaybackManager subscribes to commands before it has finished constructing, so it is made here first,
            // rather than by the phonemizer's thread while this one loads the project.
            _ = PlaybackManager.Inst;
            var project = Core.Format.Ustx.Create();
            part = AddPart(project, 0, 0, 2);
            project.AfterLoad();
            track = project.tracks[0];
            track.Singer = new TestSinger();
            project.ValidateFull();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            WaitForPhonemes(project);
            phoneme = part.phonemes.First();
            phoneme.SetExpression(project, track, Core.Format.Ustx.CLR, 1);
            track.VoiceColorNames = new[] { "soft", "strong" };
            track.VoiceColorExp = new UExpressionDescriptor("voice color", Core.Format.Ustx.CLR, false, new[] { "airy", "bright", "dark" });
            return project;
        }

        static App.Views.VoiceColorMappingDialog OpenMapping(Window owner) =>
            Assert.Single(owner.OwnedWindows.OfType<App.Views.VoiceColorMappingDialog>());

        static void Accept(Window dialog) {
            dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            HeadlessUi.Flush();
        }

        // The track bar stays usable while a remap dialog is open, so the track can change singer again. That asks
        // anew and closes the first dialog, and a late accept of it, as its OK button would have, maps nothing onto the
        // new singer.
        [Fact]
        public void ASecondSingerChangeSupersedesTheFirstRemap() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = ColoredProject(out var track, out _, out var phoneme);
            var remap = new EmbeddedHost.RemapVoiceColors();
            DocManager.Inst.AddSubscriber(remap);
            var owner = EmbeddedHost.DialogOwner();
            try {
                DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(track.TrackNo, true));
                HeadlessUi.Flush();
                var first = OpenMapping(owner);
                // Map "strong" onto "dark".
                Assert.IsType<VoiceColorMappingViewModel>(first.DataContext).ColorMappings[1].SelectedIndex = 2;

                track.Singer = new TestSinger();
                track.VoiceColorExp = new UExpressionDescriptor("voice color", Core.Format.Ustx.CLR, false, new[] { "warm", "cold" });
                DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(track.TrackNo, true));
                HeadlessUi.Flush();
                Assert.False(first.IsVisible);
                var second = OpenMapping(owner);
                Assert.NotSame(first, second);

                first.onFinish?.Invoke();
                HeadlessUi.Flush();
                Assert.Equal(1, phoneme.GetExpression(project, track, Core.Format.Ustx.CLR).Item1);
                second.Close();
                HeadlessUi.Flush();
            } finally {
                DocManager.Inst.RemoveSubscriber(remap);
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Flush();
            }
        });

        // The piano roll stays usable while the remap of every track waits on a dialog, and an edit there is an undo
        // group of its own. The mapping accepted afterwards still applies, as an undo step of its own.
        [Fact]
        public void AMappingAcceptedAfterAnEditStillApplies() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = ColoredProject(out var track, out _, out var phoneme);
            var remap = new EmbeddedHost.RemapVoiceColors();
            DocManager.Inst.AddSubscriber(remap);
            var owner = EmbeddedHost.DialogOwner();
            try {
                DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(-1, true));
                HeadlessUi.Flush();
                var dialog = OpenMapping(owner);
                Assert.IsType<VoiceColorMappingViewModel>(dialog.DataContext).ColorMappings[1].SelectedIndex = 2;

                DocManager.Inst.StartUndoGroup("test");
                DocManager.Inst.ExecuteCmd(new RenameTrackCommand(project, track, "Renamed"));
                DocManager.Inst.EndUndoGroup();

                Accept(dialog);
                Assert.Equal(2, phoneme.GetExpression(project, track, Core.Format.Ustx.CLR).Item1);
                DocManager.Inst.Undo();
                Assert.Equal(1, phoneme.GetExpression(project, track, Core.Format.Ustx.CLR).Item1);
                Assert.Equal("Renamed", track.TrackName);
            } finally {
                DocManager.Inst.RemoveSubscriber(remap);
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Flush();
            }
        });

        // Copying an imported vocal mode onto a voice color is an edit like any other: it marks a saved project
        // edited, so the application's save writes it, and Undo takes it back, so that it can be made again.
        [Fact]
        public void AnAcceptedVocalModeMappingIsAnEdit() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            var project = Core.Format.Ustx.Create();
            var part = AddPart(project, 0, 0, 2);
            var whisper = new UExpressionDescriptor("Whisper", "whp", 0, 100, 0) { type = UExpressionType.Curve };
            project.RegisterExpression(whisper);
            var curve = new UCurve(whisper);
            curve.xs.AddRange(new[] { 0, 480 });
            curve.ys.AddRange(new[] { 20, 60 });
            part.curves.Add(curve);
            project.AfterLoad();
            project.Saved = true;
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            var track = project.tracks[0];
            track.Singer = new ColoredSinger();
            var remap = new EmbeddedHost.RemapVoiceColors();
            DocManager.Inst.AddSubscriber(remap);
            var owner = EmbeddedHost.DialogOwner();
            try {
                Assert.True(DocManager.Inst.ChangesSaved);
                DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(track.TrackNo, true));
                HeadlessUi.Flush();
                var dialog = OpenMapping(owner);
                // Map "Whisper" onto "breathy", the singer's second color, whose curve is cl02.
                Assert.IsType<VoiceColorMappingViewModel>(dialog.DataContext).ColorMappings[1].SelectedIndex = 1;

                Accept(dialog);
                var copy = Assert.Single(part.curves, c => c.abbr == "cl02");
                Assert.Equal(40, copy.Sample(240));
                Assert.False(DocManager.Inst.ChangesSaved);

                DocManager.Inst.Undo();
                Assert.DoesNotContain(part.curves, c => c.abbr == "cl02" && c.xs.Count > 0);
                Assert.False(project.expressions.ContainsKey("cl02"));

                // Undo leaves an empty cl02 curve, which the same mapping fills again.
                DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(track.TrackNo, true));
                HeadlessUi.Flush();
                var again = OpenMapping(owner);
                Assert.IsType<VoiceColorMappingViewModel>(again.DataContext).ColorMappings[1].SelectedIndex = 1;
                Accept(again);
                Assert.Equal(40, Assert.Single(part.curves, c => c.abbr == "cl02").Sample(240));
            } finally {
                DocManager.Inst.RemoveSubscriber(remap);
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                HeadlessUi.Flush();
            }
        });

        [Fact]
        public void PumpRunsTheJobsWaitingWhenItIsCalled() => HeadlessUi.Run(() => {
            HeadlessUi.Flush();
            var ran = new List<DispatcherPriority>();
            foreach (var priority in new[] { DispatcherPriority.Background, DispatcherPriority.Input, DispatcherPriority.Normal }) {
                Dispatcher.UIThread.Post(() => ran.Add(priority), priority);
            }

            EmbeddedHost.RunPending();

            Assert.Equal(new[] { DispatcherPriority.Normal, DispatcherPriority.Input, DispatcherPriority.Background }, ran);
        });

        // The headless dispatcher can't ask whether input waits, so it stops running a stream of Input jobs after
        // 50 ms, as X11 input arriving would, and Pump's own job still waits behind the stream.
        [Fact]
        public void PumpReturnsDuringAStreamOfInput() => HeadlessUi.Run(() => {
            HeadlessUi.Flush();
            bool streaming = true;
            int handled = 0;
            void Next() {
                ++handled;
                if (streaming) {
                    Dispatcher.UIThread.Post(Next, DispatcherPriority.Input);
                }
            }
            Dispatcher.UIThread.Post(Next, DispatcherPriority.Input);
            var watch = Stopwatch.StartNew();

            EmbeddedHost.RunPending();
            streaming = false;
            HeadlessUi.Flush();

            Assert.InRange(watch.ElapsedMilliseconds, 40, 2000);
            Assert.True(handled > 1);
        });
    }
}
