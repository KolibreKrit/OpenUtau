using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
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
using OpenUtau.Core.Doc;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.UiTest {
    /// <summary>
    /// What the embedded host does in the piano roll. The host's native entry points need an app that hosts .NET,
    /// so these call the managed code behind them on a piano roll in a window of its own.
    /// </summary>
    public class EmbeddedHostTest {
        /// <summary>The open project as it is now.</summary>
        internal static ProjectDoc Current => DocManager.Inst.ProjectDoc;

        /// <summary>What the open project now holds of a part it was opened with.</summary>
        static VoicePartDoc Live(UVoicePart part) {
            Assert.True(Current.TryGetVoicePart(part.Id, out var live));
            return live!;
        }

        /// <summary>Opens a project as reading its file does.</summary>
        internal static void OpenProject(UProject project) =>
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(
                ProjectDocReducers.NormalizeLoaded(MutableProjectBridge.FromMutable(project))));

        /// <summary>Starts OpenUtau's core as the embedded host has it: without a main window, which would validate
        /// edits on its frames, and without OpenUtau's own recovery files.</summary>
        internal static void InitEmbedded() {
            MainWindowTest.InitCore();
            DocManager.Inst.RequestFrame = null;
            DocManager.Inst.KeepsHistoryFiles = false;
        }

        // Makes the found singers of a project's tracks the installed ones with their IDs until disposed.
        internal static IDisposable InstallSingers(UProject project) {
            var singers = SingerManager.Inst.Singers;
            var added = project.tracks.Select(track => track.Singer).OfType<USinger>().Where(singer => singer.Found).ToList();
            foreach (var singer in added) singers[singer.Id] = singer;
            return new Uninstall(added);
        }

        sealed record Uninstall(List<USinger> Singers) : IDisposable {
            public void Dispose() {
                foreach (var singer in Singers) SingerManager.Inst.Singers.Remove(singer.Id);
            }
        }

        // Track 0 has a short part at the start and a long part after a gap. Track 1 has a part of its own.
        // WithPianoRoll validates it once OpenUtau has started, so that phonemes are asked for.
        static UProject Project(out UVoicePart first, out UVoicePart second) {
            var project = Core.Format.Ustx.Create();
            project.tracks.Add(new UTrack(project) { TrackNo = 1 });
            first = AddPart(project, 0, 0, 4);
            second = AddPart(project, 0, 19200, 160);
            AddPart(project, 1, 1920, 8);
            // Without a singer, OpenUtau phonemizes to nothing. Missing, a singer's lyrics are sung as they are.
            foreach (var track in project.tracks) {
                track.singer = "test";
            }
            return project;
        }

        // A singer with no voicebank that has an oto for every lyric, so its notes become phrases to render.
        sealed class TestSinger : USinger {
            /// <summary>The one lyric it has no sample for.</summary>
            public const string Unsung = "unsung";
            readonly string id;
            public TestSinger(string id = "test", params string[] colors) {
                this.id = id;
                found = true;
                loaded = true;
                Subbanks = colors.Select(color => new USubbank(new Classic.Subbank { Color = color })).ToList();
            }
            public override string Id => id;
            public override string Name => id;
            public override USingerType SingerType => USingerType.Classic;
            public override IList<USubbank> Subbanks { get; }
            public override bool TryGetOto(string phoneme, out UOto oto) {
                oto = new UOto();
                return phoneme != Unsung;
            }
            // The phonemizer sings each lyric as it is.
            public override bool TryGetMappedOto(string phoneme, int tone, string color, out UOto oto) {
                oto = default!;
                return false;
            }
        }

        // Renders each phrase as silence, at once. Pitched, it also gives notes a pitch, as DiffSinger's does.
        sealed class SilentRenderer : IRenderer {
            public const string Name = "SILENT", PitchedName = "SILENT PITCHED";
            /// <summary>Has each phrase build fail, as the build asks the renderer for its name off the UI thread.</summary>
            public static volatile bool BuildsFail;
            readonly bool pitched;
            public SilentRenderer(bool pitched = false) {
                this.pitched = pitched;
            }
            public USingerType SingerType => pitched ? USingerType.DiffSinger : USingerType.Classic;
            public bool SupportsRenderPitch => pitched;
            public bool SupportsExpression(ExpressionDescriptorDoc descriptor) => false;
            public RenderResult Layout(RenderPhrase phrase) => new() {
                leadingMs = phrase.leadingMs,
                positionMs = phrase.positionMs,
                estimatedLengthMs = phrase.leadingMs + phrase.durationMs,
            };
            public RenderResult Render(RenderPhrase phrase, Progress progress, int trackNo,
                    CancellationTokenSource cancellation, bool isPreRender = false,
                    RenderPhraseEvents? renderEvents = null) {
                var result = Layout(phrase);
                result.samples = new float[(int)(result.estimatedLengthMs * 44100 / 1000)];
                return result;
            }
            public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) {
                // As long as a model may take, so the pitch lands once the edit's render pass has taken its phrases.
                Thread.Sleep(400);
                var ticks = Enumerable.Range(0, phrase.duration / 5).Select(i => i * 5f).ToArray();
                return new() { ticks = ticks, tones = ticks.Select(_ => 65f).ToArray() };
            }
            public ExpressionDescriptorDoc[] GetSuggestedExpressions(USinger singer, URenderSettings renderSettings) =>
                Array.Empty<ExpressionDescriptorDoc>();
            public override string ToString() => BuildsFail && !Dispatcher.UIThread.CheckAccess()
                ? throw new InvalidOperationException("The test has phrase builds fail.")
                : pitched ? PitchedName : Name;
        }

        // Gives each track the singer and renderer above, so OpenUtau renders the project's parts.
        static UProject Renderable(UProject project, bool pitched = false) {
            // Renderers makes only OpenUtau's own renderers by name.
            var renderers = (ConcurrentDictionary<string, IRenderer>)typeof(Renderers)
                .GetField("rendererCache", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            renderers[SilentRenderer.Name] = new SilentRenderer();
            renderers[SilentRenderer.PitchedName] = new SilentRenderer(pitched: true);
            foreach (var track in project.tracks) {
                track.Singer = new TestSinger();
                track.RendererSettings = new URenderSettings {
                    renderer = pitched ? SilentRenderer.PitchedName : SilentRenderer.Name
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

        static PianoRoll CreatePianoRoll() {
            // As in OpenUtau, the view model is built off the UI thread.
            var vm = System.Threading.Tasks.Task.Run(() => new PianoRollViewModel()).Result;
            var pianoRoll = new PianoRoll(vm);
            pianoRoll.InitializePianoRollWindowAsync();
            pianoRoll.ViewModel.PlaybackViewModel = new PlaybackViewModel();
            return pianoRoll;
        }

        static void ClosePianoRoll(Window window, PianoRoll pianoRoll) {
            var vm = pianoRoll.ViewModel;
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
        }

        // Loads the project, opens a part and shows the piano roll at about the size SVCoverEditor gives it.
        // beforeShow runs while the piano roll has no size yet, as when a call queued before OpenUtau was ready runs.
        // Afterwards the project is replaced by an empty one with no changes, as other tests expect.
        static void WithPianoRoll(UProject project, UVoicePart part, Action<PianoRoll> test,
                Action<PianoRoll>? beforeShow = null) => HeadlessUi.Run(() => {
            InitEmbedded();
            using var singers = InstallSingers(project);
            OpenProject(project);
            var pianoRoll = CreatePianoRoll();
            var window = new Window { Width = 1200, Height = 700, Content = pianoRoll };
            try {
                DocManager.Inst.ExecuteCmd(new LoadPartNotification(part.Id, part.position));
                HeadlessUi.Flush();
                beforeShow?.Invoke(pianoRoll);
                window.Show();
                HeadlessUi.Flush();
                test(pianoRoll);
                // Phonemes arriving after the project is replaced would belong to no project.
                WaitForPhonemes();
            } finally {
                ClosePianoRoll(window, pianoRoll);
                OpenProject(Core.Format.Ustx.Create());
                HeadlessUi.Flush();
            }
        });

        [Fact]
        public void TwoShowcaseRollsKeepIndependentParts() {
            var project = Project(out var first, out var later);
            WithPianoRoll(project, first, top => {
                var bottom = CreatePianoRoll();
                var window = new Window { Width = 1200, Height = 190, Content = bottom };
                window.Show();
                HeadlessUi.Flush();
                var a = new EmbeddedShowcase(top);
                var b = new EmbeddedShowcase(bottom);
                var upper = top.ViewModel.NotesViewModel;
                var lower = bottom.ViewModel.NotesViewModel;
                var name = Current.Tracks[0].TrackName;
                DocManager.Inst.StartUndoGroup("test");
                DocManager.Inst.ExecuteCmd(new RenameTrackCommand(Current.Tracks[0].Id, "Before preview"));
                DocManager.Inst.EndUndoGroup();
                upper.TrackHeight = 18;
                upper.TrackOffset = 50;
                upper.TickWidth = 0.5;
                upper.TickOffset = 60;
                HeadlessUi.Flush();
                var zoom = upper.TickWidth;
                var left = upper.TickOffset;
                try {
                    for (int run = 0; run < 2; run++) {
                        var middle = run == 0 ? "0.38" : "0.142";
                        var plan = $"steer=1\tpitch=1\tmiddle={middle}\tscroll=smooth\tbar=2\tswitches=0:";
                        a.Begin(run == 0);
                        b.Begin(run == 0);
                        HeadlessUi.Flush();
                        a.Update(plan + "1", 2);
                        b.Update(plan + "2", 2, (0, 8));
                        HeadlessUi.Flush();
                        // Notes span C4 to E4. Leave room for a 2.5-semitone bend above E4.
                        var high = lower.PointToToneDouble(new Avalonia.Point());
                        Assert.True(high >= 66.5, $"The top of the roll cuts the bend at {high}");
                        Assert.Equal(first.Id, upper.PartId);
                        Assert.Equal(1, lower.CurrentPartDoc!.TrackNo);
                        a.Update(plan + "1", Current.TimeAxis.TickPosToMsPos(later.position) / 1000.0);
                        HeadlessUi.Flush();
                        Assert.Equal(later.Id, upper.PartId);
                        Assert.Equal(1, lower.CurrentPartDoc!.TrackNo);
                        if (run == 1) Assert.Throws<FormatException>(() => b.Update(plan + "invalid", 2));
                        b.End();
                        a.End();
                        HeadlessUi.Flush();
                        Assert.Equal(first.Id, upper.PartId);
                        Assert.Equal(zoom, upper.TickWidth, 6);
                        Assert.Equal(left, upper.TickOffset, 6);
                        Assert.Equal(18, upper.TrackHeight);
                        Assert.Equal(50, upper.TrackOffset);
                    }
                    Assert.Equal("Before preview", Current.Tracks[0].TrackName);
                    DocManager.Inst.Undo();
                    Assert.Equal(name, Current.Tracks[0].TrackName);
                } finally {
                    b.End();
                    a.End();
                    ClosePianoRoll(window, bottom);
                }
            });
        }

        [Fact]
        public void ShowcaseFollowsTheFinalPitchOfTheVisiblePart() {
            var project = Renderable(Project(out var first, out _));
            WithPianoRoll(project, first, roll => {
                WaitForPhonemes();
                var stage = new EmbeddedShowcase(roll);
                var vm = roll.ViewModel.NotesViewModel;
                vm.ShowFinalPitch = false;
                stage.Begin(false);
                stage.Update("steer=1\tscroll=smooth\tbar=2\tswitches=0:1\ttrace=1", 0.1);
                Assert.True(vm.ShowFinalPitch);
                var view = JsonDocument.Parse(stage.Snapshot(roll)).RootElement;
                var runs = view.GetProperty("pitch").EnumerateArray().ToArray();
                Assert.NotEmpty(runs);
                Assert.Contains(runs, run => run.GetProperty("values").EnumerateArray()
                    .Any(value => Math.Abs(value.GetDouble() - first.notes.First().tone) < 0.5));
                stage.Update("steer=1\tscroll=smooth\tbar=2\tswitches=0:1\ttrace=0", 0.2);
                var silent = JsonDocument.Parse(stage.Snapshot(roll)).RootElement;
                Assert.Empty(silent.GetProperty("pitch").EnumerateArray());
                Assert.NotEqual(view.GetProperty("pitchRevision").GetInt32(), silent.GetProperty("pitchRevision").GetInt32());
                stage.End();
                Assert.False(vm.ShowFinalPitch);
            });
        }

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
        public void ShowcaseLeavesThePlayheadToAHostThatDrawsIt() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => {
                var marker = roll.FindControl<Avalonia.Controls.Shapes.Path>("PlayPos")!;
                var canvas = roll.GetVisualDescendants().OfType<Control>().First(c => c.GetType().Name == "NotesCanvas");
                int Lines() {
                    HeadlessUi.Flush();
                    var drawing = new DrawingGroup();
                    using (var context = drawing.Open()) canvas.Render(context);
                    return drawing.Children.OfType<GeometryDrawing>().Select(d => d.Geometry!.Bounds)
                        .Count(b => b.Width < 0.01 && b.Height > canvas.Bounds.Height * 0.9);
                }
                const string plan = "steer=1\tscroll=smooth\tbar=2\tswitches=0:1";
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(false);
                stage.Update(plan + "\tplayhead=host", 1);
                Assert.Equal(0, Lines());
                Assert.False(marker.IsVisible);
                var frame = JsonDocument.Parse(stage.Snapshot(roll)).RootElement;
                Assert.False(frame.GetProperty("lineVisible").GetBoolean());
                var drawn = frame.GetProperty("hostPlayhead");
                Assert.Equal(Drawn("AccentBrush2").ToUInt32().ToString("x8"), drawn.GetProperty("line").GetString());
                var fill = (ISolidColorBrush)marker.Fill!;
                Assert.Equal(new Color((byte)Math.Round(fill.Color.A * fill.Opacity), fill.Color.R, fill.Color.G, fill.Color.B).ToUInt32().ToString("x8"),
                    drawn.GetProperty("marker").GetString());
                Assert.Equal(24, frame.GetProperty("yHigh").GetDouble() - drawn.GetProperty("markerTop").GetDouble(), 3);

                stage.Update(plan, 1);
                Assert.Equal(1, Lines());
                Assert.True(marker.IsVisible);
                frame = JsonDocument.Parse(stage.Snapshot(roll)).RootElement;
                Assert.True(frame.GetProperty("lineVisible").GetBoolean());
                Assert.Equal(JsonValueKind.Null, frame.GetProperty("hostPlayhead").ValueKind);

                stage.Update(plan + "\tplayhead=host", 1);
                stage.End();
                Assert.True(marker.IsVisible);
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
                Assert.Equal(Current.TimeAxis.MsPosToNonExactTickPos(600), vm.CurrentPartDoc!.Position + vm.TickOffset, 6);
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
                        double expectedX = (Current.TimeAxis.MsPosToTickPos(hostSeconds * 1000) - part.position - left) * width;
                        Assert.InRange(Math.Abs(vm.PlayPosX - expectedX), 0, 1);
                        Assert.InRange(Math.Abs(Canvas.GetLeft(roll.FindControl<Control>("PlayPosLine")!) - expectedX), 0, 1);
                        int coarseTick = Current.TimeAxis.MsPosToTickPos(Math.Max(0, Math.Floor(hostSeconds * 8) / 8 - 0.125) * 1000);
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
            WithPianoRoll(project, part, roll => {
                var vm = roll.ViewModel.NotesViewModel;
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(true);
                HeadlessUi.Flush();
                const string plan = "steer=1\tscroll=smooth\tbar=2\tswitches=0:1";
                stage.Update(plan, 0);
                double before = vm.PlayPosX;
                double tick = Current.TimeAxis.MsPosToNonExactTickPos(2000);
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

        [Theory]
        [InlineData("1", "", true)]
        [InlineData("2", "", false)]
        [InlineData("2", "0:0.5,1.5:2", true)]
        public void ShowcaseTurnsToTheNextPhraseBeforeItsFirstWord(string singer, string frame, bool turns) {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, roll => {
                roll.ViewModel.NotesViewModel.ShowNoteParams = false;
                HeadlessUi.Flush();
                Assert.True(roll.ViewModel.NotesViewModel.Bounds.Width > 900);
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(false);
                var plan = $"steer=1\tscroll=phrases\tpitch=1\tshown=1\tstill=1\tswitches=0:1\tframe={frame}\tlines=1 0:0.5,{singer} 1.5:2";
                stage.Update(plan, 0);
                var vm = roll.ViewModel.NotesViewModel;
                var left = vm.TickOffset;
                stage.Update(plan, 0.8);
                Assert.Equal(left, vm.TickOffset);
                stage.Update(plan, 1.1);
                if (turns) Assert.True(vm.TickOffset > left + 400);
                else Assert.Equal(left, vm.TickOffset);
                Assert.Equal(0, vm.CurrentPartDoc!.TrackNo);
                stage.End();
            });
        }

        [Fact]
        public void ShowcaseKeepsTheCurrentPartUntilTheNextPartIsOnItsPage() {
            var project = Core.Format.Ustx.Create();
            var first = AddPart(project, 0, 0, 4);
            var next = AddPart(project, 0, 3840, 2);
            WithPianoRoll(project, first, roll => {
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(true);
                const string plan = "steer=1\tscroll=phrases\tbar=2\tswitches=0:1\tlines=1 0:1 1:2,1 4:4.5 4.5:5";
                stage.Update(plan, 0.5);
                double left = roll.ViewModel.NotesViewModel.TickOffset;
                stage.Update(plan, 2.02);
                Assert.Equal(first.Id, roll.ViewModel.NotesViewModel.PartId);
                Assert.Equal(left, roll.ViewModel.NotesViewModel.TickOffset);
                stage.Update(plan, 3.6);
                Assert.Equal(next.Id, roll.ViewModel.NotesViewModel.PartId);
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
            WithPianoRoll(project, first, roll => {
                var stage = new EmbeddedShowcase(roll);
                stage.Begin(true);
                stage.Update($"steer=1\tscroll={scrolling}\tbar=2\tswitches=0:1\tlines=1 0:0.5 0.5:1,1 2:2.5 2.5:3", 1.6);
                Assert.Equal(next.Id, roll.ViewModel.NotesViewModel.PartId);
                stage.End();
                Assert.Equal(first.Id, roll.ViewModel.NotesViewModel.PartId);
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
                Assert.Equal(1, vm.CurrentPartDoc!.TrackNo);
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
                var axis = Current.TimeAxis;
                double Seconds(double ticks) => axis.TickPosToMsPos(ticks) / 1000;
                double offset = vm.CurrentPartDoc!.Position + vm.TickOffset;
                Assert.Equal(0.25, Seconds(offset), 3);
                Assert.Equal(3.25, Seconds(offset + vm.ViewportTicks), 3);
                stage.Update(plan, 0.7);
                Assert.Equal(offset, vm.CurrentPartDoc.Position + vm.TickOffset, 3);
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
                Assert.Equal(first.Id, vm.PartId);
                Assert.Equal(0.3, vm.TickWidth);
                Assert.Equal(240, vm.TickOffset);
                Assert.Equal(18, vm.TrackHeight);
                Assert.Equal(50, vm.TrackOffset);
            });
        }

        // A note as the application names one it read.
        static object Told(NoteDoc note) => new { position = note.Position, duration = note.Duration, tone = note.Tone, lyric = note.Lyric };

        [Fact]
        public void NoteBatchChangesTwoPartsAndOneUndoRestoresBoth() {
            var project = Project(out var first, out var second);
            WithPianoRoll(project, first, pianoRoll => {
                var a = Live(first).Notes[0];
                var b = Live(second).Notes[0];
                object edit(VoicePartDoc part, NoteDoc note, string lyric) => new {
                    track = part.TrackNo, group = EmbeddedNoteEdits.Id(part), offset = part.Position,
                    before = new[] { Told(note) },
                    after = new[] { new { position = note.Position, duration = note.Duration, tone = note.Tone + 2, lyric } }
                };
                var request = JsonSerializer.Serialize(new[] { edit(Live(first), a, "new first"), edit(Live(second), b, "new second") });
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(Current, request));
                Assert.Equal("new first", Live(first).Notes[0].Lyric);
                Assert.Equal("new second", Live(second).Notes[0].Lyric);
                DocManager.Inst.Undo();
                Assert.Equal(a, Live(first).Notes[0]);
                Assert.Equal(b, Live(second).Notes[0]);
            });
        }

        [Fact]
        public void StaleSourcePartMoveRefusesTheWholeNoteBatch() {
            var project = Project(out var first, out var second);
            WithPianoRoll(project, first, pianoRoll => {
                var a = Live(first).Notes[0];
                var b = Live(second).Notes[0];
                var request = JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(Live(first)), offset = first.position,
                    before = new[] { Told(a) },
                    after = new[] { new { position = a.Position, duration = a.Duration, tone = 72, lyric = "changed" } },
                    source = new[] { new { group = EmbeddedNoteEdits.Id(Live(second)), offset = second.position,
                        position = b.Position, duration = b.Duration, tone = b.Tone, lyric = b.Lyric } }
                } });
                DocManager.Inst.StartUndoGroup("test");
                DocManager.Inst.ExecuteCmd(new MovePartCommand(second.Id, second.position + 480, second.trackNo));
                DocManager.Inst.EndUndoGroup();
                Assert.Equal("changed", EmbeddedNoteEdits.Apply(Current, request));
                Assert.Equal(a, Live(first).Notes[0]);
                Assert.NotEqual("changed", a.Lyric);
            });
        }

        [Fact]
        public void TwoEditsCannotPutTheirNotesInTheSameEmptySpace() {
            var project = Project(out var first, out var second);
            WithPianoRoll(project, first, pianoRoll => {
                var notes = Live(first).Notes;
                var edits = notes.Select(note => new {
                    track = 0, group = EmbeddedNoteEdits.Id(Live(first)), offset = first.position,
                    before = new[] { Told(note) },
                    after = new[] { new { position = 2400, duration = 480, tone = note.Tone, lyric = note.Lyric } }
                });
                Assert.Equal("occupied", EmbeddedNoteEdits.Apply(Current, JsonSerializer.Serialize(edits)));
                Assert.Equal(notes, Live(first).Notes);
            });
        }

        static string NoteEdit(UVoicePart part, IEnumerable<NoteDoc> removed, params object[] after) => JsonSerializer.Serialize(new[] { new {
            track = part.trackNo, group = EmbeddedNoteEdits.Id(Live(part)), offset = part.position,
            before = removed.Select(Told),
            after
        } });

        static void GiveDetails(UProject project, UNote note) {
            note.pitch.data = new List<PitchPoint> { new PitchPoint(-40, 0), new PitchPoint(0, 12), new PitchPoint(10, -7) };
            note.vibrato.length = 55;
            note.tuning = 13;
            note.phonemeExpressions.Add(new UExpression(project.expressions[Core.Format.Ustx.VEL]) { index = 0, value = 140 });
            note.phonemeOverrides.Add(new UPhonemeOverride { index = 0, phoneme = "kept" });
        }

        static void AssertHasDetails(NoteDoc note) {
            Assert.Equal(new[] { (-40f, 0f), (0f, 12f), (10f, -7f) }, note.Pitch.Data.Select(p => (p.X, p.Y)));
            Assert.Equal(55f, note.Vibrato.Length);
            Assert.Equal(13, note.Tuning);
            var expression = Assert.Single(note.PhonemeExpressions);
            Assert.Equal((Core.Format.Ustx.VEL, 140f), (expression.Abbr, expression.Value));
            Assert.Equal("kept", Assert.Single(note.PhonemeOverrides).Phoneme);
        }

        static void AssertHasNewNotesPitch(NoteDoc note) =>
            Assert.Equal(NoteDoc.CreateDefault(note.Tone, note.Position, note.Duration).Pitch.Data, note.Pitch.Data);

        [Fact]
        public void EmptiedPartTakesANewOrdinaryNote() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(Current, NoteEdit(first, Live(first).Notes)));
                Assert.Empty(Live(first).Notes);
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(Current, NoteEdit(first, Array.Empty<NoteDoc>(),
                    new { position = 240, duration = 120, tone = 64, lyric = "new" })));
                var made = Assert.Single(Live(first).Notes);
                Assert.Equal(new[] { 240, 120, 64 }, new[] { made.Position, made.Duration, made.Tone });
                AssertHasNewNotesPitch(made);
                DocManager.Inst.FlushValidation();
                HeadlessUi.Flush();
            });
        }

        [Fact]
        public void NewNoteAskedToCopyNothingTakesNothingFromTheNoteBesideIt() {
            var project = Project(out var first, out _);
            GiveDetails(project, first.notes.First());
            WithPianoRoll(project, first, pianoRoll => {
                var kept = Live(first).Notes[0];
                var request = NoteEdit(first, new[] { kept },
                    new { position = kept.Position, duration = kept.Duration, tone = kept.Tone, lyric = kept.Lyric, from = 0 },
                    new { position = 19000, duration = 120, tone = 64, lyric = "new", from = -1 });
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(Current, request));
                AssertHasDetails(Live(first).Notes[0]);
                var made = Live(first).Notes[^1];
                Assert.Equal("new", made.Lyric);
                AssertHasNewNotesPitch(made);
                Assert.Equal(0, made.Tuning);
                Assert.Empty(made.PhonemeExpressions);
                Assert.Empty(made.PhonemeOverrides);
            });
        }

        [Fact]
        public void ReadStateBringsBackARemovedNotesDetailsAtItsNewPlace() {
            var project = Project(out var first, out _);
            GiveDetails(project, first.notes.First());
            WithPianoRoll(project, first, pianoRoll => {
                var note = Live(first).Notes[0];
                using var read = JsonDocument.Parse(EmbeddedNoteEdits.Snapshot(Current, statesOf: 0));
                var state = read.RootElement.GetProperty("notes").EnumerateArray().First().GetProperty("state").GetString();
                var position = note.Position;
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(Current, NoteEdit(first, new[] { note })));
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(Current, NoteEdit(first, Array.Empty<NoteDoc>(),
                    new { position = position + 1, duration = 100, tone = 70, lyric = "back", state })));
                var back = Live(first).Notes[0];
                Assert.Equal(new[] { position + 1, 100, 70 }, new[] { back.Position, back.Duration, back.Tone });
                Assert.Equal("back", back.Lyric);
                AssertHasDetails(back);
                DocManager.Inst.FlushValidation();
                HeadlessUi.Flush();
                DocManager.Inst.Undo();
                Assert.DoesNotContain(Live(first).Notes, n => n.Lyric == "back");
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
                var notes = Live(first).Notes;
                Assert.Equal("bad-request", EmbeddedNoteEdits.Apply(Current, NoteEdit(first, new[] { notes[0] },
                    new { position = 19000, duration = 120, tone = 64, lyric = "new", state })));
                Assert.Equal(notes, Live(first).Notes);
            });
        }

        static void PitchCurve(UProject project, UVoicePart part, int from, int to, int y) {
            var curve = new UCurve(project.expressions[Core.Format.Ustx.PITD]);
            for (var x = from; x <= to; x += 5) {
                curve.xs.Add(x);
                curve.ys.Add(y);
            }
            part.curves.Add(curve);
        }

        static (int x, int y)[] Samples(UVoicePart part, int from, int to) {
            var curve = Live(part).FindCurve(Core.Format.Ustx.PITD);
            return Enumerable.Range(from, to - from + 1).Select(x => (x, curve?.Sample(x, 0) ?? 0)).ToArray();
        }

        // The same points, each within a cent: a point the fork adds just outside a span holds the old curve's value in whole
        // cents, so a slope across the span's edge can round the other way.
        static void AssertNear(IEnumerable<(int x, int y)> expected, IEnumerable<(int x, int y)> actual) {
            Assert.Equal(expected.Select(p => p.x), actual.Select(p => p.x));
            Assert.All(expected.Zip(actual), p => Assert.InRange(p.Second.y, p.First.y - 1, p.First.y + 1));
        }

        static (int x, int y)[] Points(UVoicePart part) {
            var curve = Live(part).FindCurve(Core.Format.Ustx.PITD);
            return curve == null ? Array.Empty<(int, int)>() : curve.Xs.Zip(curve.Ys).ToArray();
        }

        [Fact]
        public void PitchSpanReplacesThePartsCurveThereAloneAndOneUndoBringsItBackWithTheNote() {
            var project = Project(out var first, out _);
            PitchCurve(project, first, 0, 1915, 7);
            WithPianoRoll(project, first, pianoRoll => {
                var was = Points(first);
                var note = Live(first).Notes[1];
                var request = JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(Live(first)), offset = first.position,
                    before = new[] { Told(note) },
                    after = new[] { new { position = note.Position, duration = note.Duration, tone = note.Tone + 2, lyric = note.Lyric, from = 0 } },
                    pitch = new[] { new { from = 400, to = 600, xs = new[] { 400, 500, 600 }, ys = new[] { 100, 120, 140 } } }
                } });
                var sampled = Samples(first, 0, 2000);
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(Current, request));
                Assert.Equal(note.Tone + 2, Live(first).Notes[1].Tone);
                Assert.Equal(new[] { (400, 100), (500, 120), (600, 140) }, Points(first).Where(p => p.x >= 400 && p.x <= 600));
                AssertNear(sampled.Where(p => p.x < 400 || p.x > 600), Samples(first, 0, 2000).Where(p => p.x < 400 || p.x > 600));
                DocManager.Inst.Undo();
                Assert.Equal(note, Live(first).Notes[1]);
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
            if (xs.Length > 0) first.curves.Add(new UCurve(project.expressions[Core.Format.Ustx.PITD]) { xs = xs.ToList(), ys = ys.ToList() });
            WithPianoRoll(project, first, pianoRoll => {
                var was = Points(first);
                var sampled = Samples(first, 0, 1200);
                var request = JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(Live(first)), offset = first.position,
                    before = Array.Empty<object>(), after = Array.Empty<object>(),
                    pitch = new[] { new { from = 400, to = 600, xs = new[] { 400, 600 }, ys = new[] { 200, 200 } } }
                } });
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(Current, request));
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
            PitchCurve(project, first, 0, 1915, 7);
            WithPianoRoll(project, first, pianoRoll => {
                DocManager.Inst.ApplyTransientDocEdit(EmbeddedNoteEdits.MarkPitch);
                if (drawn) {
                    DocManager.Inst.ApplyTransientDocEdit(doc => ProjectDocReducers.UpdateVoicePart(doc, first.Id, part => {
                        var curve = part.FindCurve(Core.Format.Ustx.PITD)!;
                        return part.WithCurve(new CurveDoc(curve.Abbr, curve.Xs, curve.Ys.SetItem(10, 30)));
                    }));
                }
                var request = JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(Live(first)), offset = first.position,
                    before = Array.Empty<object>(), after = Array.Empty<object>(),
                    pitch = new[] { new { from = 400, to = 600, xs = new[] { 400, 600 }, ys = new[] { 200, 200 } } }
                } });
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(Current, request));
                Assert.Equal(drawn, Drawn(first));
                DocManager.Inst.Undo();
                Assert.Equal(drawn, Drawn(first));
                DocManager.Inst.Redo();
                Assert.Equal(drawn, Drawn(first));
            });
        }

        [Fact]
        public void PitchSpanOnAnUnmarkedPartWithoutPointsLeavesItTheHostsThroughUndo() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                string Span(int y) => JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(Live(first)), offset = first.position,
                    before = Array.Empty<object>(), after = Array.Empty<object>(),
                    pitch = new[] { new { from = 400, to = 600, xs = new[] { 400, 600 }, ys = new[] { y, y } } }
                } });
                Assert.False(Drawn(first));
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(Current, Span(200)));
                Assert.False(Drawn(first));
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(Current, Span(100)));
                Assert.False(Drawn(first));
                DocManager.Inst.Undo();
                DocManager.Inst.Undo();
                Assert.False(Drawn(first));
                DocManager.Inst.Redo();
                Assert.False(Drawn(first));
            });
        }

        static bool Drawn(UVoicePart part) {
            using var read = JsonDocument.Parse(EmbeddedNoteEdits.Snapshot(Current, statesOf: part.trackNo));
            return read.RootElement.GetProperty("references").EnumerateArray().Single(r => r.GetProperty("group").GetString() == EmbeddedNoteEdits.Id(Live(part)))
                .GetProperty("pitch").GetProperty("drawn").GetBoolean();
        }

        [Fact]
        public void PitchSpanAloneGivesAPartWithoutACurveOneWithinItsLimitsAndLeavesItsNotes() {
            var project = Project(out var first, out _);
            WithPianoRoll(project, first, pianoRoll => {
                var notes = Live(first).Notes;
                var request = JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(Live(first)), offset = first.position,
                    before = Array.Empty<object>(), after = Array.Empty<object>(),
                    pitch = new[] { new { from = 0, to = 10, xs = new[] { 0, 5, 10 }, ys = new[] { -5000, 30, 5000 } } }
                } });
                Assert.Equal("ok", EmbeddedNoteEdits.Apply(Current, request));
                Assert.Equal(notes, Live(first).Notes);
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
            PitchCurve(project, first, 0, 1915, 7);
            WithPianoRoll(project, first, pianoRoll => {
                var was = Points(first);
                var notes = Live(first).Notes;
                var note = notes[1];
                var request = JsonSerializer.Serialize(new[] { new {
                    track = 0, group = EmbeddedNoteEdits.Id(Live(first)), offset = first.position,
                    before = new[] { Told(note) },
                    after = new[] { new { position = note.Position, duration = note.Duration, tone = note.Tone + 2, lyric = note.Lyric, from = 0 } },
                    pitch = new[] { new { from, to, xs, ys } }
                } });
                Assert.Equal("bad-request", EmbeddedNoteEdits.Apply(Current, request));
                Assert.Equal(notes, Live(first).Notes);
                Assert.Equal(was, Points(first));
            });
        }

        static void Seek(int tick) {
            DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(tick));
            HeadlessUi.Flush();
        }

        internal static void WaitForPhonemes() {
            var clock = Stopwatch.StartNew();
            DocManager.Inst.FlushValidation();
            while (Current.Parts.OfType<VoicePartDoc>().Any(p => !AppSession.Current.WorkGraph.ArePhonemesUpToDate(p.Id))) {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "Phonemes didn't arrive");
                Thread.Sleep(10);
                HeadlessUi.Flush();
            }
        }

        static JsonElement Snapshot() {
            using var json = JsonDocument.Parse(EmbeddedMix.Snapshot(Current, false));
            return json.RootElement.Clone();
        }

        // Reads snapshots, as the application gets them while OpenUtau renders, until no part is rendering or failed.
        static JsonElement Rendered() {
            var clock = Stopwatch.StartNew();
            while (true) {
                var snapshot = Snapshot();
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
        static JsonElement RenderAll() {
            WaitForPhonemes();
            DocManager.Inst.ExecuteCmd(new PreRenderNotification());
            return Rendered();
        }

        static void ChangeLyric(UVoicePart part, string lyric) {
            DocManager.Inst.StartUndoGroup("test");
            DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(part.Id, Live(part).Notes[0].Id, lyric));
            DocManager.Inst.EndUndoGroup();
            DocManager.Inst.FlushValidation();
        }

        // A part whose audio is current has no "outdated" at all.
        static void AssertCurrent(JsonElement part) => Assert.False(part.TryGetProperty("outdated", out _));

        static void AssertSelected(IEnumerable<UNote> notes, NotesViewModel notesVm) =>
            Assert.Equal(notes.Select(n => n.Id), notesVm.Selection.ResolveSelectedDocs().Select(n => n.Id));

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
                OpenProject(empty);
                var part = new UVoicePart { trackNo = 0, position = 1920, Duration = 1920 };
                DocManager.Inst.StartUndoGroup("test");
                DocManager.Inst.ExecuteCmd(new AddPartCommand(MutableProjectBridge.FromMutable(part)));
                DocManager.Inst.EndUndoGroup();
                DocManager.Inst.ExecuteCmd(new LoadPartNotification(part.Id, 0));
                DocManager.Inst.Undo();
                HeadlessUi.Flush();
                Assert.Equal(anotherPart ? 1 : 0, Current.Parts.Length);
                Assert.Null(pianoRoll.ViewModel.NotesViewModel.PartId);

                EmbeddedHost.BindEmptyEditorUndo(pianoRoll, pianoRoll);
                var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
                pianoRoll.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Z, KeyModifiers = command | KeyModifiers.Shift });
                HeadlessUi.Flush();

                Assert.Equal(anotherPart ? 2 : 1, Current.Parts.Length);
                Assert.Contains(Current.Parts, p => p.Id == part.Id);
                Assert.Equal(part.Id, pianoRoll.ViewModel.NotesViewModel.PartId);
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
                Assert.Equal(first.Id, notesVm.PartId);
                Seek(first.End + 960);
                Assert.Equal(first.Id, notesVm.PartId);
                Seek(second.position + 40 * 480);
                Assert.Equal(first.Id, notesVm.PartId);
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
                Assert.Equal(part.Id, notesVm.PartId);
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
                Assert.Equal(second.Id, notesVm.PartId);
                AssertSelected(wanted, notesVm);
                AssertShown(notesVm, wanted);
                // The first note starts about a quarter of the way across.
                Assert.Equal(0.25, (wanted[0].position - notesVm.TickOffset) / notesVm.ViewportTicks, 2);

                // Without selecting, the selection stays as it was.
                var others = second.notes.Skip(10).Take(1).ToList();
                Assert.True(EmbeddedHost.ShowNotesIn(pianoRoll, 0, new[] { second.position + others[0].position }, false));
                HeadlessUi.Flush();
                AssertSelected(wanted, notesVm);
                AssertShown(notesVm, others);

                Assert.False(EmbeddedHost.ShowNotesIn(pianoRoll, 0, new[] { 7 }, true));
                Assert.False(EmbeddedHost.ShowNotesIn(pianoRoll, 5, ticks, true));
                Assert.Equal(second.Id, notesVm.PartId);
                AssertSelected(wanted, notesVm);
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
                Assert.Equal(second.Id, notesVm.PartId);
                AssertSelected(wanted, notesVm);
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
                Assert.Equal(second.Id, notesVm.PartId);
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
                Assert.Equal(second.Id, notesVm.PartId);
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
                Assert.Equal(second.Id, notesVm.PartId);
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
                Assert.Equal(first.Id, notesVm.PartId);
                Assert.True(EmbeddedHost.ShowPartIn(pianoRoll, 1, 0));
                Assert.Equal(other.Id, notesVm.PartId);
                Assert.False(EmbeddedHost.ShowPartIn(pianoRoll, 5, 0));
                Assert.Equal(other.Id, notesVm.PartId);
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
                    WaitForPhonemes();
                    EmbeddedHost.Listen(told.Add);
                    DocManager.Inst.StartUndoGroup("test");
                    DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(first.Id, first.notes.First().Id, "la"));
                    using (var json = JsonDocument.Parse(EmbeddedNotes.PhonemesJson(Current))) {
                        Assert.True(json.RootElement.GetProperty("pending").GetBoolean());
                        Assert.True(json.RootElement.GetProperty("tracks")[0].GetProperty("pending").GetBoolean());
                    }
                    DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(first.Id, first.notes.ElementAt(1).Id, "li"));
                    DocManager.Inst.EndUndoGroup();
                    // Never told within a call into OpenUtau.
                    Assert.Empty(told);

                    WaitForPhonemes();
                    Assert.Contains(0, told);
                    using (var json = JsonDocument.Parse(EmbeddedNotes.PhonemesJson(Current))) {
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
            Renderable(project);
            WithPianoRoll(project, part, pianoRoll => {
                var snapshot = Snapshot();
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
                DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(first.Id, first.notes.First().Id, "la"));
                DocManager.Inst.EndUndoGroup();
                DocManager.Inst.FlushValidation();

                using var json = JsonDocument.Parse(EmbeddedMix.Snapshot(Current, true));
                var root = json.RootElement;
                int rendering = root.GetProperty("rendering").GetInt32();
                Assert.Equal(2, root.GetProperty("tracks").GetArrayLength());
                Assert.Equal("", root.GetProperty("tracks")[0].GetProperty("singer").GetString());
                // The edited part waits for its phonemes, and a part is listed only once it has audio.
                Assert.InRange(rendering, 1, 3);
                Assert.Equal(3 - rendering, root.GetProperty("parts").GetArrayLength());
                Assert.False(root.GetProperty("saved").GetBoolean());
                var song = root.GetProperty("song");
                Assert.Equal(0, song.GetProperty("tempos")[0].GetProperty("position").GetInt32());
                Assert.Equal(120, song.GetProperty("tempos")[0].GetProperty("bpm").GetDouble());
                Assert.Equal(4, song.GetProperty("timeSignatures")[0].GetProperty("beatPerBar").GetInt32());
                Assert.Equal(Current.Tracks[1].TrackName, song.GetProperty("tracks")[1].GetProperty("name").GetString());
                // Voice parts in track order, then by position: the edited one, the long one, then track 2's.
                var parts = song.GetProperty("parts");
                Assert.Equal(new[] { 0, 19200, 1920 }, parts.EnumerateArray().Select(p => p.GetProperty("position").GetInt32()));
                Assert.Equal(1, parts[2].GetProperty("trackNo").GetInt32());
                Assert.Equal("part at 19200", parts[1].GetProperty("name").GetString());
                // OpenUtau lengthens a part to the beat after its last note.
                Assert.Equal(Live(second).Duration, parts[1].GetProperty("duration").GetInt32());
                Assert.True(Live(second).Duration > 160 * 480);
                var notes = parts[0].GetProperty("notes");
                Assert.Equal(4, notes.GetArrayLength());
                Assert.Equal("la", notes[0].GetProperty("lyric").GetString());
                Assert.Equal("a", notes[1].GetProperty("lyric").GetString());
                Assert.Equal(480, notes[1].GetProperty("position").GetInt32());
                Assert.Equal(480, notes[1].GetProperty("duration").GetInt32());
                Assert.Equal(61, notes[1].GetProperty("tone").GetInt32());

                using var unchanged = JsonDocument.Parse(EmbeddedMix.Snapshot(Current, false));
                Assert.False(unchanged.RootElement.TryGetProperty("song", out _));
                // The song names a singer by its ID, as the USTX does.
                string withSinger = "";
                TrackBarTest.WithInstalled(new TestSinger(), () => withSinger = EmbeddedMix.Snapshot(Current, true));
                using var named = JsonDocument.Parse(withSinger);
                Assert.Equal("test", named.RootElement.GetProperty("song").GetProperty("tracks")[1].GetProperty("singer").GetString());
                // A singer that isn't installed keeps the ID its file named, as loading the file leaves it.
                DocManager.Inst.ApplyTransientDocEdit(doc => ProjectDocReducers.UpdateTrack(doc, doc.Tracks[1].Id,
                    track => track with { SingerId = "missing-singer" }));
                using var missing = JsonDocument.Parse(EmbeddedMix.Snapshot(Current, true));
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
                WithPianoRoll(project, first, pianoRoll => {
                    WaitForPhonemes();
                    Assert.Null(Renderers.ResolveRenderer(Current.Tracks[0]));
                    AppSession.Current.WorkGraph.TryGetRenderPhrases(first.Id, out var phrases);
                    Assert.True(phrases.IsDefaultOrEmpty);
                    Assert.Equal(0, Snapshot().GetProperty("rendering").GetInt32());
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
                var before = RenderAll().GetProperty("parts")[0].GetProperty("audioHash").GetString();
                int Count(string name) => Snapshot().GetProperty(name).GetInt32();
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

                    var failed = Snapshot();
                    Assert.Equal((0, waiting), (failed.GetProperty("rendering").GetInt32(), failed.GetProperty("failed").GetInt32()));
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
                var rendered = Rendered().GetProperty("parts")[0];
                Assert.NotEqual(before, rendered.GetProperty("audioHash").GetString());
                AssertCurrent(rendered);
            });
        }

        [Fact]
        public void AnEditedPartIsOutdatedUntilItRendersAgain() {
            var project = Renderable(Project(out var first, out _));
            WithPianoRoll(project, first, pianoRoll => {
                EmbeddedMix.Listen(null);
                var parts = RenderAll().GetProperty("parts");
                Assert.Equal(3, parts.GetArrayLength());
                Assert.All(parts.EnumerateArray(), AssertCurrent);
                var before = parts[0].GetProperty("audioHash").GetString();

                ChangeLyric(first, "la");

                // Only the edited part is outdated, and it keeps its last audio until the new audio is in.
                parts = Snapshot().GetProperty("parts");
                Assert.Equal(3, parts.GetArrayLength());
                Assert.Equal(before, parts[0].GetProperty("audioHash").GetString());
                Assert.True(parts[0].GetProperty("outdated").GetBoolean());
                AssertCurrent(parts[1]);
                AssertCurrent(parts[2]);

                var rendered = Rendered().GetProperty("parts")[0];
                Assert.NotEqual(before, rendered.GetProperty("audioHash").GetString());
                AssertCurrent(rendered);
            });
        }

        [Fact]
        public void AnEditUndoneBeforeItRendersLeavesThePartCurrentWithTheSameAudio() {
            var project = Renderable(Project(out var first, out _));
            WithPianoRoll(project, first, pianoRoll => {
                EmbeddedMix.Listen(null);
                var before = RenderAll().GetProperty("parts")[0].GetProperty("audioHash").GetString();

                ChangeLyric(first, "la");
                var outdated = Snapshot().GetProperty("parts")[0];
                Assert.Equal(before, outdated.GetProperty("audioHash").GetString());
                Assert.True(outdated.GetProperty("outdated").GetBoolean());
                DocManager.Inst.Undo();

                // The part names the same audio as it did while outdated, and its entry still changes, so a snapshot
                // that differs from the last one sent tells the application the part is current again.
                var current = Rendered().GetProperty("parts")[0];
                Assert.Equal(before, current.GetProperty("audioHash").GetString());
                AssertCurrent(current);
                Assert.NotEqual(outdated.GetRawText(), current.GetRawText());
            });
        }

        // Collects the snapshots the application is sent while the test runs, with no render pass to tell of anything,
        // so that only the edits, the phonemes and the phrase builds can bring one.
        static void WithSnapshotsSent(Action<Func<Func<JsonElement, bool>, JsonElement>> test) {
            var ready = typeof(EmbeddedHost).GetField("ready", BindingFlags.NonPublic | BindingFlags.Static)!;
            var prefs = Core.Util.Preferences.Default;
            bool preRender = prefs.PreRender;
            var sent = new List<JsonElement>();
            JsonElement Until(Func<JsonElement, bool> wanted) {
                var clock = Stopwatch.StartNew();
                while (sent.Count == 0 || !wanted(sent[^1])) {
                    Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5),
                        $"The application wasn't told. The last of {sent.Count}: {(sent.Count > 0 ? sent[^1] : default)}");
                    Thread.Sleep(10);
                    HeadlessUi.Flush();
                }
                return sent[^1];
            }
            ready.SetValue(null, true);
            prefs.PreRender = false;
            try {
                EmbeddedMix.Listen(text => {
                    using var json = JsonDocument.Parse(text);
                    sent.Add(json.RootElement.Clone());
                });
                test(Until);
            } finally {
                EmbeddedMix.Listen(null);
                prefs.PreRender = preRender;
                ready.SetValue(null, false);
            }
        }

        // Lets the wait between songs pass, so the next edit's snapshot is posted, not left to a timer, which only a
        // main loop runs.
        static void LetSongsPass() => Thread.Sleep(150);

        static int Number(JsonElement snapshot, string name) => snapshot.GetProperty(name).GetInt32();

        // Whether every part is current or silent. An edit can have OpenUtau build the other parts' phrases again too.
        static bool Settled(JsonElement snapshot) => Number(snapshot, "rendering") == 0 && Number(snapshot, "failed") == 0;

        static bool Outdated(JsonElement snapshot) => snapshot.GetProperty("parts")[0].TryGetProperty("outdated", out _);

        [Fact]
        public void TheAppIsToldWhenAPhraseBuildMakesAnUndonePartCurrent() {
            var project = Renderable(Project(out var first, out _));
            WithPianoRoll(project, first, pianoRoll => {
                RenderAll();
                WithSnapshotsSent(until => {
                    var before = until(Settled).GetProperty("parts")[0].GetProperty("audioHash").GetString();
                    LetSongsPass();
                    ChangeLyric(first, "la");
                    until(Outdated);
                    WaitForPhonemes();

                    LetSongsPass();
                    DocManager.Inst.Undo();

                    var current = until(s => Settled(s) && !Outdated(s));
                    Assert.Equal(before, current.GetProperty("parts")[0].GetProperty("audioHash").GetString());
                });
            });
        }

        [Fact]
        public void TheAppIsToldWhenAPhraseBuildLandsAfterTheRenderPassFailed() {
            var project = Renderable(Project(out var first, out _));
            WithPianoRoll(project, first, pianoRoll => {
                RenderAll();
                WithSnapshotsSent(until => {
                    until(Settled);
                    LetSongsPass();
                    ChangeLyric(first, "la");
                    until(Outdated);
                    WaitForPhonemes();

                    LetSongsPass();
                    DocManager.Inst.Undo();
                    DocManager.Inst.ExecuteCmd(new ToastNotification("Pianoroll", "Failed to pre-render.", "errors.failed.prerender"));

                    until(s => Settled(s) && !Outdated(s));
                });
            });
        }

        [Fact]
        public void TheAppIsToldWhenAnEditLeavesAPartNothingToSing() {
            var project = Renderable(Project(out var first, out _));
            WithPianoRoll(project, first, pianoRoll => {
                RenderAll();
                WithSnapshotsSent(until => {
                    Assert.Equal(3, until(Settled).GetProperty("parts").GetArrayLength());

                    LetSongsPass();
                    DocManager.Inst.StartUndoGroup("test");
                    foreach (var note in Live(first).Notes) {
                        DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(first.Id, note.Id, TestSinger.Unsung));
                    }
                    DocManager.Inst.EndUndoGroup();

                    until(s => Settled(s) && s.GetProperty("parts").GetArrayLength() == 2);
                });
            });
        }

        [Fact]
        public void TheAppIsToldWhenAPhraseBuildFails() {
            var project = Renderable(Project(out var first, out _));
            WithPianoRoll(project, first, pianoRoll => {
                RenderAll();
                WithSnapshotsSent(until => {
                    Assert.Equal(3, until(Settled).GetProperty("parts").GetArrayLength());
                    LetSongsPass();
                    try {
                        SilentRenderer.BuildsFail = true;
                        ChangeLyric(first, "la");
                        // The part has no phrases to wait for. Its phonemes arrive before the build fails, so they
                        // can't tell of it.
                        until(s => Settled(s) && s.GetProperty("parts").GetArrayLength() < 3);
                    } finally {
                        SilentRenderer.BuildsFail = false;
                    }
                });
            });
        }

        [Fact]
        public void FastLivePitchRendersInAHost() {
            var project = Renderable(Project(out var first, out _), pitched: true);
            var prefs = Core.Util.Preferences.Default;
            int mode = prefs.RealTimePitchMode;
            WithPianoRoll(project, first, pianoRoll => {
                EmbeddedMix.Listen(null);
                RenderAll();
                try {
                    EmbeddedHost.RenderFastLivePitch();
                    prefs.RealTimePitchMode = (int)Core.Util.LivePitchMode.Fast;
                    DocManager.Inst.StartUndoGroup("test");
                    DocManager.Inst.ExecuteCmd(new MoveNoteCommand(first.Id, Live(first).Notes[0].Id, 0, 1));
                    DocManager.Inst.EndUndoGroup();

                    var clock = Stopwatch.StartNew();
                    while (Live(first).FindCurve(Core.Format.Ustx.PITD)?.IsEmpty != false) {
                        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "No live pitch was drawn");
                        Thread.Sleep(10);
                        HeadlessUi.Flush();
                    }

                    AssertCurrent(Rendered().GetProperty("parts")[0]);
                } finally {
                    prefs.RealTimePitchMode = mode;
                    Core.DiffSinger.RealTimePitchGenerationService.PreRendersFast = false;
                }
            });
        }

        [Fact]
        public void ClearingThePhraseCacheRendersThePartAgainInAHost() {
            var project = Renderable(Project(out var first, out _));
            WithPianoRoll(project, first, pianoRoll => {
                EmbeddedMix.Listen(null);
                var before = RenderAll().GetProperty("parts")[0].GetProperty("audioHash").GetString();
                var embedded = App.App.Embedded;
                try {
                    App.App.Embedded = true;
                    pianoRoll.ViewModel.NotesViewModel.SelectAllNotes();
                    pianoRoll.ViewModel.NotesViewModel.ClearPhraseCache();
                    Assert.True(Snapshot().GetProperty("parts")[0].GetProperty("outdated").GetBoolean());

                    var part = Rendered().GetProperty("parts")[0];
                    Assert.Equal(before, part.GetProperty("audioHash").GetString());
                    Assert.Equal(0, EmbeddedMix.ReadAudio(before!, out _));
                } finally {
                    App.App.Embedded = embedded;
                }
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
                    WaitForPhonemes();
                    EmbeddedHost.Listen(change => log.Add($"told {change}"));
                    DocManager.Inst.AddSubscriber(arrive);
                    DocManager.Inst.StartUndoGroup("test");
                    foreach (var note in first.notes) {
                        DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(first.Id, note.Id, "o"));
                    }
                    DocManager.Inst.EndUndoGroup();
                    Assert.Empty(log);
                    WaitForPhonemes();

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
                    DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(first.Id, first.notes.First().Id, "u"));
                    DocManager.Inst.EndUndoGroup();
                    WaitForPhonemes();
                    Assert.DoesNotContain(log, entry => entry.StartsWith("told"));
                } finally {
                    EmbeddedHost.Listen(null);
                    DocManager.Inst.RemoveSubscriber(arrive);
                }
            });
        }

        // Notes each part whose phonemes arrive though the open project doesn't have it.
        sealed class ForeignPhonemes : ICmdSubscriber {
            public readonly List<Guid> parts = new();
            public void OnNext(UCommand cmd, bool isUndo) {
                if (cmd is PhonemizedNotification phonemized && !Current.TryGetPart(phonemized.PartId, out _)) {
                    parts.Add(phonemized.PartId);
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
                    WaitForPhonemes();
                    DocManager.Inst.AddSubscriber(foreign);
                    var source = Path.Combine(folder, "song.svp");
                    File.WriteAllText(source, svp);
                    EmbeddedHost.Import(source, Path.Combine(folder, "song.ustx"));
                    Assert.True(File.Exists(Path.Combine(folder, "song.ustx")));

                    // The phonemizer takes requests in order, and answers a batch of them at once, so answers for the
                    // import arrive by the time an edit made after it has its phonemes, or straight after.
                    ChangeLyric(first, "o");
                    WaitForPhonemes();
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
        static void WithTracks(Action<UVoicePart, string> test) {
            var project = Project(out var first, out _);
            project.tempos[0].bpm = 96;
            project.tracks[0].TrackName = "Lead";
            project.tracks[1].TrackName = "Harmony";
            var folder = Path.Combine(Path.GetTempPath(), "OpenUtauEmbeddedTrackTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            WithPianoRoll(project, first, _ => {
                try {
                    test(first, folder);
                } finally {
                    Directory.Delete(folder, recursive: true);
                }
            });
        }

        static IEnumerable<(int position, int notes)> PartsOf(int trackNo) =>
            Current.Parts.OfType<VoicePartDoc>().Where(p => p.TrackNo == trackNo)
                .OrderBy(p => p.Position).Select(p => (p.Position, p.Notes.Length));

        [Fact]
        public void AddedTracksFollowTheOthersAndOneUndoTakesThemAway() => WithTracks((_, folder) => {
            var copy = Core.Format.Ustx.Create();
            AddPart(copy, 0, 960, 3);
            copy.tracks[0].singer = "test";
            var source = Path.Combine(folder, "copy.ustx");
            Core.Format.Ustx.Save(source, copy);

            var added = EmbeddedHost.AddTracks(source, "Lead 2");
            Assert.Equal(Current.Tracks[2].Id, added.Id);
            Assert.Equal(new[] { "Lead", "Harmony", "Lead 2" }, Current.Tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { (960, 3) }, PartsOf(2));
            Assert.Equal(96, Current.TimeAxis.Tempos[0].Bpm);
            WaitForPhonemes();

            DocManager.Inst.Undo();
            Assert.Equal(new[] { "Lead", "Harmony" }, Current.Tracks.Select(t => t.TrackName));
            Assert.Empty(PartsOf(2));
            DocManager.Inst.Redo();
            Assert.Equal(new[] { "Lead", "Harmony", "Lead 2" }, Current.Tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { (960, 3) }, PartsOf(2));
        });

        // A SynthV copy's vocal modes come in as curves of their own, such as Whisper, which a DiffSinger singer sings
        // only once they are copied onto one of its voice colors. Adding the copy offers that, as opening it does.
        [Fact]
        public void AnAddedTrackOffersToMapItsVocalModes() => WithTracks((_, folder) => {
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
                copy.tracks[0].Singer = singer;
                var source = Path.Combine(folder, "copy.ustx");
                Core.Format.Ustx.Save(source, copy);

                EmbeddedHost.AddTracks(source, "Lead 2");
                HeadlessUi.Flush();
                var dialog = OpenMapping(EmbeddedHost.DialogOwner());
                // Map "Whisper" onto "breathy", the singer's second color, whose curve is cl02.
                Assert.IsType<VoiceColorMappingViewModel>(dialog.DataContext).ColorMappings[1].SelectedIndex = 1;
                Accept(dialog);

                var added = Assert.Single(Current.Parts.OfType<VoicePartDoc>(), p => p.TrackNo == 2);
                Assert.Equal(40, Assert.Single(added.Curves, c => c.Abbr == "cl02").Sample(1200, 0));
            } finally {
                DocManager.Inst.RemoveSubscriber(remap);
                singers.Remove(singer.Id);
            }
        });

        [Fact]
        public void ATrackTheProjectOpenedWithIsRemovedByItsNumber() => WithTracks((_, folder) => {
            var removed = Path.Combine(folder, "harmony.ustx");
            var track = EmbeddedHost.SaveAndRemoveNumbered(1, removed);
            Assert.Equal("Harmony", track?.TrackName);
            Assert.Equal(new[] { "Lead" }, Current.Tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { "Harmony" }, Core.Format.Ustx.Load(removed).tracks.Select(t => t.TrackName));
        });

        [Theory]
        [InlineData(-1)]
        [InlineData(2)]
        public void ANumberWithNoTrackRemovesNothing(int number) => WithTracks((_, folder) => {
            var removed = Path.Combine(folder, "none.ustx");
            Assert.Null(EmbeddedHost.SaveAndRemoveNumbered(number, removed));
            Assert.Equal(new[] { "Lead", "Harmony" }, Current.Tracks.Select(t => t.TrackName));
            Assert.False(File.Exists(removed));
        });

        [Fact]
        public void ARemovedTrackIsSavedAloneAndAddsBackAsItWas() => WithTracks((first, folder) => {
            var removed = Path.Combine(folder, "lead.ustx");
            EmbeddedHost.SaveAndRemove(Current.Tracks[0], removed);
            Assert.Equal(new[] { "Harmony" }, Current.Tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { (1920, 8) }, PartsOf(0));
            Assert.DoesNotContain(Current.Parts, p => p.Id == first.Id);

            var alone = Core.Format.Ustx.Load(removed);
            Assert.Equal(new[] { "Lead" }, alone.tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { (0, 4), (19200, 160) },
                alone.parts.OfType<UVoicePart>().OrderBy(p => p.position).Select(p => (p.position, p.notes.Count)));
            Assert.All(alone.parts, p => Assert.Equal(0, p.trackNo));
            Assert.Equal(96, alone.tempos[0].bpm);

            DocManager.Inst.Undo();
            Assert.Equal(new[] { "Lead", "Harmony" }, Current.Tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { (0, 4), (19200, 160) }, PartsOf(0));
            Assert.Equal(new[] { (1920, 8) }, PartsOf(1));

            DocManager.Inst.Redo();
            EmbeddedHost.AddTracks(removed, "Lead");
            Assert.Equal(new[] { "Harmony", "Lead" }, Current.Tracks.Select(t => t.TrackName));
            Assert.Equal(new[] { (0, 4), (19200, 160) }, PartsOf(1));
        });

        // Saves a one-track copy of the project's second track as a USTX in the folder, and gives its path.
        static string HarmonyCopy(string folder) {
            var source = Path.Combine(folder, "harmony.ustx");
            var copy = Core.Format.Ustx.Create();
            AddPart(copy, 0, 960, 3);
            Core.Format.Ustx.Save(source, copy);
            return source;
        }

        [Fact]
        public void AnAddedTrackTakesTheNameNumberedWhenATrackHasIt() => WithTracks((_, folder) => {
            var source = HarmonyCopy(folder);
            Assert.Equal("Lead 2", EmbeddedHost.AddTracks(source, "Lead").TrackName);
            Assert.Equal("Lead 3", EmbeddedHost.AddTracks(source, "Lead").TrackName);
            Assert.Equal("Verse", EmbeddedHost.AddTracks(source, "Verse").TrackName);
        });

        [Fact]
        public void ATrackPutBackKeepsItsNameWhenATrackHasIt() => WithTracks((_, folder) => {
            Assert.Equal("Lead", EmbeddedHost.AddTracksNamed(HarmonyCopy(folder), "Lead").TrackName);
            Assert.Equal(2, Current.Tracks.Count(t => t.TrackName == "Lead"));
        });

        // The application waits for a snapshot taken after it changes a track, and this one reads as the last one did.
        [Fact]
        public void ASnapshotFollowsATrackPutBackAsItWas() => WithTracks((_, folder) => {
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
            foreach (var part in Current.Parts) {
                DocManager.Inst.ExecuteCmd(new RemovePartCommand(part.Id));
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
        public void ATrackKeepsItsIdThroughARenameAndOpenUtausUndo() => WithTracks((_, folder) => {
            var added = EmbeddedHost.AddTracks(HarmonyCopy(folder), "Lead 2");
            int id = EmbeddedHost.IdOf(added);
            DocManager.Inst.StartUndoGroup("test");
            DocManager.Inst.ExecuteCmd(new RenameTrackCommand(added.Id, "Verse"));
            DocManager.Inst.ExecuteCmd(new RenameTrackCommand(Current.Tracks[1].Id, "Lead 2"));
            DocManager.Inst.EndUndoGroup();
            Assert.Equal(added.Id, EmbeddedHost.TrackWithId(id)?.Id);
            Assert.NotEqual(id, EmbeddedHost.IdOf(Current.Tracks[1]));

            EmbeddedHost.SaveAndRemove(added, Path.Combine(folder, "verse.ustx"));
            Assert.Null(EmbeddedHost.TrackWithId(id));
            DocManager.Inst.Undo();
            Assert.Equal(added.Id, EmbeddedHost.TrackWithId(id)?.Id);
            Assert.Equal("Verse", EmbeddedHost.TrackWithId(id)?.TrackName);
        });

        // The projects OpenUtau opens, by file.
        sealed class Opened : ICmdSubscriber {
            public readonly List<string> files = new();
            public void OnNext(UCommand cmd, bool isUndo) {
                if (cmd is LoadProjectNotification load) {
                    files.Add(load.Project.FilePath);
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
            InitEmbedded();
            var folder = Path.Combine(Path.GetTempPath(), "OpenUtauEmbeddedOpenTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var opened = new Opened();
            OpenProject(Core.Format.Ustx.Create());
            DocManager.Inst.AddSubscriber(opened);
            try {
                test(folder, opened);
            } finally {
                DocManager.Inst.RemoveSubscriber(opened);
                HeadlessUi.Errors.Clear();
                OpenProject(Core.Format.Ustx.Create());
                HeadlessUi.Flush();
                Directory.Delete(folder, recursive: true);
            }
        });

        static string Saved(string folder, string name) {
            var path = Path.Combine(folder, name);
            var project = Project(out _, out _);
            project.name = name;
            Core.Format.Ustx.Save(path, project);
            return path;
        }

        [Fact]
        public void AProjectOpensAfterTheCallWithTheOldOneOpenUntilThen() => WithOpening((folder, opened) => {
            var path = Saved(folder, "song.ustx");
            var before = Current;

            EmbeddedHost.Open(path);
            Assert.True(EmbeddedHost.Opening);
            Assert.Same(before, Current);
            Assert.Empty(opened.files);

            OpenAndWait();
            Assert.Equal(new[] { path }, opened.files);
            Assert.Equal(path, Current.FilePath);
            Assert.Equal(3, Current.Parts.Length);
            Assert.Null(EmbeddedHost.Unopened);
        });

        [Fact]
        public void ACopyKeepsUnsavedChangesAndOpensAsItsProjectWithThemUnsaved() => WithOpening((folder, opened) => {
            var path = Saved(folder, "song.ustx");
            OpenAndWait(path);
            var saved = File.ReadAllText(path);
            DocManager.Inst.StartUndoGroup("test");
            DocManager.Inst.ExecuteCmd(new RenameTrackCommand(Current.Tracks[0].Id, "Edited"));
            DocManager.Inst.EndUndoGroup();
            var copy = Path.Combine(folder, "recovery.ustx");

            EmbeddedHost.WriteCopy(copy);
            Assert.False(DocManager.Inst.ChangesSaved);
            Assert.Equal(path, Current.FilePath);
            Assert.Equal(saved, File.ReadAllText(path));
            Assert.Equal(new[] { "recovery.ustx", "song.ustx" }, Directory.GetFiles(folder).Select(Path.GetFileName).Order());

            EmbeddedHost.Open(path, copy);
            OpenAndWait();
            Assert.Equal(new[] { path, path }, opened.files);
            Assert.Equal(path, Current.FilePath);
            Assert.Equal("Edited", Current.Tracks[0].TrackName);
            Assert.Equal(3, Current.Parts.Length);
            Assert.False(DocManager.Inst.ChangesSaved);
            Assert.Equal(saved, File.ReadAllText(path));

            // The project opened as saved has no changes.
            OpenAndWait(path);
            Assert.NotEqual("Edited", Current.Tracks[0].TrackName);
            Assert.True(DocManager.Inst.ChangesSaved);

            EmbeddedHost.Open(path, copy);
            OpenAndWait();
            Assert.True(EmbeddedHost.Save());
            Assert.True(DocManager.Inst.ChangesSaved);
            OpenAndWait(path);
            Assert.Equal("Edited", Current.Tracks[0].TrackName);
        });

        // The application's Save As writes the project for its new place, saves the session that names it, and only then
        // moves the project there, so a session it couldn't save leaves the project where it was.
        [Fact]
        public void AProjectMovesToTheFileWrittenForItWithItsUndoAndLeavesTheOldFile() => WithOpening((folder, opened) => {
            var path = Saved(folder, "song.ustx");
            OpenAndWait(path);
            var saved = File.ReadAllText(path);
            var project = Current.Id;
            var wave = new UWavePart { FilePath = Path.Combine(folder, "take.wav"), name = "take", trackNo = 0 };
            DocManager.Inst.StartUndoGroup("test");
            DocManager.Inst.ExecuteCmd(new AddPartCommand(MutableProjectBridge.FromMutable(wave)));
            DocManager.Inst.ExecuteCmd(new RenameTrackCommand(Current.Tracks[0].Id, "Edited"));
            DocManager.Inst.EndUndoGroup();
            var media = Directory.CreateDirectory(Path.Combine(folder, "new.media")).FullName;
            var own = Path.Combine(media, "new.ustx");

            EmbeddedHost.WriteAs(own);
            Assert.Equal(path, Current.FilePath);
            Assert.False(DocManager.Inst.ChangesSaved);
            Assert.Contains("../take.wav", File.ReadAllText(own).Replace('\\', '/'));

            EmbeddedHost.Move(own);
            Assert.Equal(project, Current.Id);
            Assert.Equal(new[] { path }, opened.files);
            Assert.Equal(own, Current.FilePath);
            Assert.True(DocManager.Inst.ChangesSaved);
            Assert.Equal(saved, File.ReadAllText(path));

            DocManager.Inst.Undo();
            Assert.NotEqual("Edited", Current.Tracks[0].TrackName);
            Assert.False(DocManager.Inst.ChangesSaved);
            DocManager.Inst.Redo();
            Assert.True(DocManager.Inst.ChangesSaved);
            DocManager.Inst.StartUndoGroup("test");
            DocManager.Inst.ExecuteCmd(new RenameTrackCommand(Current.Tracks[0].Id, "Later"));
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
            Assert.Equal(path, Current.FilePath);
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
            Assert.Equal("", Current.FilePath);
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
                DocManager.Inst.StartUndoGroup("test");
                DocManager.Inst.ExecuteCmd(new RenameTrackCommand(Current.Tracks[0].Id, "One"));
                DocManager.Inst.ExecuteCmd(new RenameTrackCommand(Current.Tracks[0].Id, "Two"));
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

        // Added tracks come in as one change of the project rather than a command each.
        [Fact]
        public void AnAddedTrackItsUndoAndItsRedoAreEachToldOnce() => WithTracks((_, folder) => {
            WaitForPhonemes();
            var told = new List<int>();
            EmbeddedHost.Listen(told.Add);
            try {
                void AssertToldOnce(Action change) {
                    told.Clear();
                    change();
                    WaitForPhonemes();
                    Assert.Single(told, kind => kind == 1);
                }
                var source = HarmonyCopy(folder);
                AssertToldOnce(() => EmbeddedHost.AddTracks(source, "Lead 2"));
                AssertToldOnce(() => DocManager.Inst.Undo());
                AssertToldOnce(() => DocManager.Inst.Redo());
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
            Assert.Empty(Current.Parts);
            Assert.Contains(HeadlessUi.Errors.Snapshot(), error => error.Contains(path));
            using var snapshot = JsonDocument.Parse(EmbeddedMix.Snapshot(Current, false));
            Assert.Equal(path, snapshot.RootElement.GetProperty("unopened").GetString());

            OpenAndWait(Saved(folder, "song.ustx"));
            Assert.Null(EmbeddedHost.Unopened);
            using var next = JsonDocument.Parse(EmbeddedMix.Snapshot(Current, false));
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
            InitEmbedded();
            var directory = Path.Combine(Path.GetTempPath(), "OpenUtauEmbeddedSaveTest", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "song.ustx");
            try {
                OpenProject(Core.Format.Ustx.Create());
                Assert.True(DocManager.Inst.SaveProject(path));
                DocManager.Inst.StartUndoGroup();
                DocManager.Inst.ExecuteCmd(new RenameTrackCommand(Current.Tracks[0].Id, "Renamed"));
                DocManager.Inst.EndUndoGroup();
                File.SetAttributes(path, FileAttributes.ReadOnly);
                HeadlessUi.Errors.Clear();

                // SaveProject, which the app calls, reports this to the app as an error.
                Assert.False(EmbeddedHost.Save());
                Assert.False(DocManager.Inst.ChangesSaved);
                Assert.Equal(path, Current.FilePath);
                // The project has still been saved to its file before.
                Assert.True(Current.Saved);
                Assert.Contains(HeadlessUi.Errors.Snapshot(), error => error.Contains(path));

                File.SetAttributes(path, FileAttributes.Normal);
                Assert.True(EmbeddedHost.Save());
                Assert.True(DocManager.Inst.ChangesSaved);
            } finally {
                HeadlessUi.Errors.Clear();
                OpenProject(Core.Format.Ustx.Create());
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

        // A singer of three voice colors, singing notes whose first is colored 1: the old second color, "strong".
        static UProject ColoredProject(USinger? singer = null) {
            var project = Core.Format.Ustx.Create();
            var part = AddPart(project, 0, 0, 2);
            part.notes.First().phonemeExpressions.Add(new UExpression(Core.Format.Ustx.CLR) { index = 0, value = 1 });
            project.tracks[0].Singer = singer ?? new TestSinger("test", "airy", "bright", "dark");
            return project;
        }

        // The color the first note of the open project sings.
        static float SungColor() => Assert.Single(((VoicePartDoc)Current.Parts[0]).Notes[0].PhonemeExpressions,
            e => e.Abbr == Core.Format.Ustx.CLR).Value;

        // Adds an imported vocal mode, Whisper, drawn from the first height at 0 to the second at 480.
        static void AddWhisper(UProject project, UVoicePart part, int from, int to) {
            var whisper = new UExpressionDescriptor("Whisper", "whp", 0, 100, 0) { type = UExpressionType.Curve };
            project.RegisterExpression(whisper);
            var curve = new UCurve(whisper);
            curve.xs.AddRange(new[] { 0, 480 });
            curve.ys.AddRange(new[] { from, to });
            part.curves.Add(curve);
        }

        // Opens the project with its singers installed and the embedded host answering remaps, and gives the test the
        // window that owns their dialogs. With oldColors, the first track's notes were written for those voice colors,
        // as after a singer change in the track bar.
        static void WithRemaps(UProject project, string[]? oldColors, Action<Window> test) => HeadlessUi.Run(() => {
            InitEmbedded();
            using var singers = InstallSingers(project);
            OpenProject(project);
            WaitForPhonemes();
            if (oldColors != null) {
                DocManager.Inst.ApplyTransientDocEdit(doc => ProjectDocReducers.UpdateTrack(doc, doc.Tracks[0].Id,
                    track => track with { VoiceColorNames = ImmutableArray.Create(oldColors) }));
            }
            var remap = new EmbeddedHost.RemapVoiceColors();
            DocManager.Inst.AddSubscriber(remap);
            try {
                test(EmbeddedHost.DialogOwner());
            } finally {
                DocManager.Inst.RemoveSubscriber(remap);
                OpenProject(Core.Format.Ustx.Create());
                HeadlessUi.Flush();
            }
        });

        static readonly string[] SoftAndStrong = { "soft", "strong" };

        static void AskToRemap(int trackNo) {
            DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(trackNo, true));
            HeadlessUi.Flush();
        }

        static App.Views.VoiceColorMappingDialog OpenMapping(Window owner) =>
            Assert.Single(owner.OwnedWindows.OfType<App.Views.VoiceColorMappingDialog>());

        // Maps the second of the old colors or modes onto one of the singer's colors.
        static void MapSecondOnto(App.Views.VoiceColorMappingDialog dialog, int color) =>
            Assert.IsType<VoiceColorMappingViewModel>(dialog.DataContext).ColorMappings[1].SelectedIndex = color;

        static void Accept(Window dialog) {
            dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            HeadlessUi.Flush();
        }

        // The standalone OpenUtau's main window asks how to map a singer's other colors; the embedded host has no main
        // window, so it asks itself, over the piano roll.
        [Fact]
        public void ASingerWithOtherVoiceColorsAsksHowToMapThem() => WithRemaps(ColoredProject(), SoftAndStrong, owner => {
            AskToRemap(0);
            var dialog = OpenMapping(owner);
            var mapping = Assert.IsType<VoiceColorMappingViewModel>(dialog.DataContext);
            // The first color is the default one.
            Assert.Equal(new[] { "(Default)", "strong" }, mapping.ColorMappings.Select(m => m.Name));
            dialog.Close();
            HeadlessUi.Flush();
            Assert.False(owner.IsVisible);
        });

        // The application can replace the project while a remap dialog is open, since DialogOwner blocks nothing. The
        // dialog closes, and accepting it late, as its OK button would have, leaves the new project as it was. The
        // project is replaced by itself, whose track and singer have the same IDs, as when a file is opened again.
        [Fact]
        public void ReplacingTheProjectDismissesAPendingRemap() {
            var project = ColoredProject();
            // As a project opened from its file is.
            project.Saved = true;
            WithRemaps(project, SoftAndStrong, owner => {
                AskToRemap(0);
                var dialog = OpenMapping(owner);
                MapSecondOnto(dialog, 2);

                OpenProject(project);
                WaitForPhonemes();
                Assert.False(dialog.IsVisible);
                Assert.Empty(owner.OwnedWindows.OfType<App.Views.VoiceColorMappingDialog>());

                dialog.onFinish?.Invoke();
                HeadlessUi.Flush();
                Assert.True(DocManager.Inst.ChangesSaved);
                Assert.Equal(1, SungColor());
            });
        }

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
        public void ReplacingTheProjectStopsTheRemapOfEveryTrack() => WithRemaps(ColoredProject(new ColoredSinger()), SoftAndStrong, owner => {
            AskToRemap(-1);
            OpenMapping(owner);

            // The replacement has an imported vocal mode on its first track.
            var replacement = Core.Format.Ustx.Create();
            AddWhisper(replacement, AddPart(replacement, 0, 0, 2), 0, 50);
            replacement.Saved = true;
            OpenProject(replacement);
            HeadlessUi.Flush();

            Assert.Empty(owner.OwnedWindows.OfType<App.Views.VoiceColorMappingDialog>());
            Assert.DoesNotContain(((VoicePartDoc)Current.Parts[0]).Curves, c => c.Abbr.StartsWith("cl"));
            Assert.True(DocManager.Inst.ChangesSaved);
        });

        // The track bar stays usable while a remap dialog is open, so the track can change singer again. That asks
        // anew and closes the first dialog, and a late accept of it, as its OK button would have, maps nothing onto the
        // new singer.
        [Fact]
        public void ASecondSingerChangeSupersedesTheFirstRemap() => WithRemaps(ColoredProject(), SoftAndStrong, owner => {
            var other = new TestSinger("other", "cold", "warm");
            TrackBarTest.WithInstalled(other, () => {
                AskToRemap(0);
                var first = OpenMapping(owner);
                MapSecondOnto(first, 2);

                DocManager.Inst.StartUndoGroup("test");
                DocManager.Inst.ExecuteCmd(new TrackChangeSingerCommand(Current.Tracks[0].Id, other));
                DocManager.Inst.EndUndoGroup();
                AskToRemap(0);
                Assert.False(first.IsVisible);
                var second = OpenMapping(owner);
                Assert.NotSame(first, second);

                first.onFinish?.Invoke();
                HeadlessUi.Flush();
                Assert.Equal(1, SungColor());
                second.Close();
                HeadlessUi.Flush();
            });
        });

        // The piano roll stays usable while the remap of every track waits on a dialog, and an edit there is an undo
        // group of its own. The mapping accepted afterwards still applies, as an undo step of its own.
        [Fact]
        public void AMappingAcceptedAfterAnEditStillApplies() => WithRemaps(ColoredProject(), SoftAndStrong, owner => {
            AskToRemap(-1);
            var dialog = OpenMapping(owner);
            MapSecondOnto(dialog, 2);

            DocManager.Inst.StartUndoGroup("test");
            DocManager.Inst.ExecuteCmd(new RenameTrackCommand(Current.Tracks[0].Id, "Renamed"));
            DocManager.Inst.EndUndoGroup();

            Accept(dialog);
            Assert.Equal(2, SungColor());
            DocManager.Inst.Undo();
            Assert.Equal(1, SungColor());
            Assert.Equal("Renamed", Current.Tracks[0].TrackName);
        });

        // Copying an imported vocal mode onto a voice color is an edit like any other: it marks a saved project
        // edited, so the application's save writes it, and Undo takes it back, so that it can be made again.
        [Fact]
        public void AnAcceptedVocalModeMappingIsAnEdit() {
            var project = Core.Format.Ustx.Create();
            AddWhisper(project, AddPart(project, 0, 0, 2), 20, 60);
            project.tracks[0].Singer = new ColoredSinger();
            project.Saved = true;
            // The mode copied onto "breathy", the singer's second color, whose curve is cl02.
            CurveDoc? Breathy() => ((VoicePartDoc)Current.Parts[0]).FindCurve("cl02");
            WithRemaps(project, null, owner => {
                Assert.True(DocManager.Inst.ChangesSaved);
                for (int i = 0; i < 2; ++i) {
                    AskToRemap(0);
                    var dialog = OpenMapping(owner);
                    MapSecondOnto(dialog, 1);
                    Accept(dialog);
                    Assert.Equal(40, Breathy()?.Sample(240, 0));
                    Assert.False(DocManager.Inst.ChangesSaved);

                    DocManager.Inst.Undo();
                    Assert.Null(Breathy());
                    Assert.False(Current.TryGetExpression("cl02", out _));
                }
            });
        }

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
