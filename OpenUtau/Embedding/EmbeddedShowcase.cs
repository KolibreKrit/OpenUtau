using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using OpenUtau.Core.Render;
using System.Linq;
using System.Globalization;
using System.Text.Json;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Rendering.Composition;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Doc;

namespace OpenUtau.App.Embedding {
    public sealed class EmbeddedShowcase {
        readonly PianoRoll roll;
        readonly NotesCanvas canvas;
        record PartSpan(Guid Part, int First, int End);
        readonly List<PartSpan> partSpans = new();
        Control? frameOrigin;
        double drawnPlayheadX;
        Guid? part;
        double tickWidth, tickOffset, trackHeight, trackOffset;
        bool active, showTips, showPhoneme, showWaveform, playheadWasVisible, highlightWasVisible, markerWasVisible, updating;
        Control? playheadLine, playheadHighlight;
        Avalonia.Controls.Shapes.Path? playheadMarker;
        // The host's overlay is another window, which reaches the screen a frame before or after this one. While the
        // view glides, a frame moves the playhead far enough to leave the overlay's light, so the host can draw both.
        bool hostDrawsPlayhead;
        double hostSeconds;
        bool held;
        string scrolling = "";
        long externalViewWrites;
        double inputHostSeconds, pendingSeconds;
        string pendingPlan = "";
        bool frameQueued, trace, showFinalPitch;
        readonly PitchState pitchState = new();
        record PitchRun(double on, double step, float[] values);

        sealed class PitchState {
            ImmutableArray<RenderPhrase> previousPhrases;
            Guid? visiblePart;
            int deliveredRevision;
            PitchRun[] runsForPart = Array.Empty<PitchRun>();
            public int Revision { get; private set; }
            public PitchRun[]? Pending => Revision == Volatile.Read(ref deliveredRevision) ? null : runsForPart;
            public void Delivered(int revision) => Volatile.Write(ref deliveredRevision, revision);

            public void Update(VoicePartDoc? visible, bool trace) {
                var current = ImmutableArray<RenderPhrase>.Empty;
                if (trace && visible != null && Core.Execution.AppSession.Current.WorkGraph.TryGetRenderPhrases(visible.Id, out var found))
                    current = found;
                if (visiblePart == visible?.Id && previousPhrases == current) return;
                previousPhrases = current;
                visiblePart = visible?.Id;
                Revision++;
                var runs = new List<PitchRun>();
                var axis = DocManager.Inst.ProjectDoc.TimeAxis;
                foreach (var phrase in current) {
                    double At(int i) => axis.TickPosToMsPos(phrase.position - phrase.leading + i * 5) / 1000;
                    var values = phrase.pitches;
                    for (int i = 0; i + 1 < values.Length;) {
                        if (!(values[i] > 0 && values[i + 1] > 0)) { i++; continue; }
                        int first = i;
                        double start = At(i), step = At(i + 1) - start;
                        i++;
                        while (i + 1 < values.Length && values[i + 1] > 0 &&
                               Math.Abs(At(i + 1) - start - step * (i + 1 - first)) < 1e-7) i++;
                        var points = new float[i - first + 1];
                        for (int j = 0; j < points.Length; j++) points[j] = values[first + j] / 100;
                        runs.Add(new PitchRun(start, step, points));
                    }
                }
                runsForPart = runs.ToArray();
            }

        }

        record Drawing(string Frame, int Revision);
        Drawing drawing = new("", 0);
        readonly List<Action> restoreChrome = new();

        public EmbeddedShowcase(PianoRoll roll) {
            this.roll = roll;
            canvas = roll.GetVisualDescendants().OfType<NotesCanvas>().First();
        }

        public string RenderedFrame => Volatile.Read(ref drawing).Frame;

        public string ReadFrame() {
            var drawn = Volatile.Read(ref drawing);
            pitchState.Delivered(drawn.Revision);
            return drawn.Frame;
        }

        // The overlay reads only the camera and clock of a batch the compositor has drawn. New host samples
        // coalesce until the next render frame, so a faster JUCE display callback cannot run ahead of the roll.
        EmbeddedShowcase? lower;
        string lowerPlan = "";
        (double Left, double Right)? window;

        public void RequestFrame(string plan, double seconds, Control origin, EmbeddedShowcase? other = null, string otherPlan = "") {
            lower = other;
            lowerPlan = otherPlan;
            pendingPlan = plan;
            pendingSeconds = seconds;
            frameOrigin = origin;
            if (!active || frameQueued) return;
            var top = TopLevel.GetTopLevel(roll);
            if (top == null) return;
            frameQueued = true;
            top.RequestAnimationFrame(_ => {
                frameQueued = false;
                if (!active || frameOrigin == null) return;
                DrawNext(pendingPlan, pendingSeconds, frameOrigin, null);
                lower?.DrawNext(lowerPlan, pendingSeconds, frameOrigin, window);
            });
        }

        void DrawNext(string plan, double seconds, Control origin, (double Left, double Right)? sharedWindow) {
            if (!active) return;
            frameOrigin = origin;
            window = null;
            Update(plan, seconds, sharedWindow);
            canvas.InvalidateVisual();
        }

        void DrawFrame(DrawingContext context) {
            if (!active) return;
            var vm = roll.ViewModel.NotesViewModel;
            drawnPlayheadX = vm.PlayPosX;
            if (!hostDrawsPlayhead) {
                context.DrawLine(new Pen(ThemeManager.AccentBrush2, 1), new Point(drawnPlayheadX, 0),
                    new Point(drawnPlayheadX, vm.Bounds.Height));
            }
            if (frameOrigin == null) return;
            var snapshot = new Drawing(Snapshot(frameOrigin), pitchState.Revision);
            var batch = ElementComposition.GetElementVisual(canvas)!.Compositor.RequestCompositionBatchCommitAsync();
            batch.Rendered.ContinueWith(_ => {
                if (Volatile.Read(ref active)) Volatile.Write(ref drawing, snapshot);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        public void Begin(bool hideChrome) {
            if (active) return;
            var vm = roll.ViewModel.NotesViewModel;
            part = vm.PartId;
            partSpans.Clear();
            foreach (var voice in DocManager.Inst.ProjectDoc.Parts.OfType<VoicePartDoc>().Where(p => p.Notes.Length > 0))
                partSpans.Add(new PartSpan(voice.Id, voice.Position + voice.Notes.Min(n => n.Position),
                    voice.Position + voice.Notes.Max(n => n.End)));
            showFinalPitch = vm.ShowFinalPitch;
            showTips = vm.ShowTips;
            vm.ShowTips = false;
            tickWidth = vm.TickWidth;
            tickOffset = vm.TickOffset;
            trackHeight = vm.TrackHeight;
            trackOffset = vm.TrackOffset;
            active = true;
            canvas.HostedFrame += DrawFrame;
            vm.SetHostPlayPos(DocManager.Inst.playPosTick);
            playheadLine = roll.FindControl<Control>("PlayPosLine");
            playheadWasVisible = playheadLine?.IsVisible ?? false;
            playheadLine?.SetCurrentValue(Control.IsVisibleProperty, false);
            playheadHighlight = roll.FindControl<Control>("PlayPosHighlight");
            highlightWasVisible = playheadHighlight?.IsVisible ?? false;
            playheadHighlight?.SetCurrentValue(Control.IsVisibleProperty, false);
            playheadMarker = roll.FindControl<Avalonia.Controls.Shapes.Path>("PlayPos");
            markerWasVisible = playheadMarker?.IsVisible ?? false;
            hostDrawsPlayhead = false;
            vm.PropertyChanged += ViewChanged;
            frame = null;
            showPhoneme = vm.ShowPhoneme;
            showWaveform = vm.ShowWaveform;
            if (hideChrome) {
                vm.ShowPhoneme = vm.ShowWaveform = false;
                var grid = roll.GetVisualDescendants().OfType<Grid>().First();
                for (int i = 0; i < grid.RowDefinitions.Count; ++i) {
                    if (i == 2 || i == 3) continue;
                    var row = grid.RowDefinitions[i];
                    var height = row.Height;
                    var min = row.MinHeight;
                    restoreChrome.Add(() => { row.MinHeight = min; row.Height = height; });
                    row.MinHeight = 0;
                    row.Height = new GridLength(0);
                }
                foreach (var child in grid.Children.Where(c => Grid.GetRow(c) != 2 && Grid.GetRow(c) != 3)) {
                    var visible = child.IsVisible;
                    restoreChrome.Add(() => child.IsVisible = visible);
                    child.IsVisible = false;
                }
                for (int i = 2; i < grid.ColumnDefinitions.Count; ++i) {
                    var column = grid.ColumnDefinitions[i];
                    var width = column.Width;
                    restoreChrome.Add(() => column.Width = width);
                    column.Width = new GridLength(0);
                }
            }
        }

        void ViewChanged(object? sender, PropertyChangedEventArgs e) {
            if (!updating && (e.PropertyName == "TickOffset" || e.PropertyName == "TickWidth")) ++externalViewWrites;
        }

        record Phrase(double On, double Off);
        record Frame(double Left, double Right, double? Centre, double? PhraseOn);
        Frame? frame;
        int frameTrack = -1;
        string frameLines = "";
        bool sharedFrame;
        double frameWidth;
        long sequence;
        static double Number(string value) => double.Parse(value, CultureInfo.InvariantCulture);
        static Dictionary<string, string> Fields(string plan) => plan.Split('\t')
            .Where(f => f.Contains('=')).Select(f => f.Split('=', 2)).ToDictionary(f => f[0], f => f[1]);

        static List<Phrase> Phrases(string lines, int? singer, double room) {
            var result = new List<Phrase>();
            foreach (var line in lines.Split(',', StringSplitOptions.RemoveEmptyEntries)) {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (singer.HasValue && int.Parse(fields[0], CultureInfo.InvariantCulture) != singer.Value) continue;
                var words = fields.Skip(1).Select(f => f.Split(':')).Select(f => new Phrase(Number(f[0]), Number(f[1]))).ToList();
                for (int first = 0; first < words.Count;) {
                    double on = words[first].On, off = words.Skip(first).Max(w => w.Off);
                    int after = words.Count;
                    int count = (int)Math.Ceiling((off - on) / room - 1e-6);
                    if (count > 1) {
                        double goal = on + (off - on) / count, best = double.PositiveInfinity, reach = words[first].Off;
                        for (int j = first + 1; j < words.Count; ++j) {
                            if (reach - on > room && j > first + 1) break;
                            double score = Math.Abs(words[j].On - goal) - Math.Max(0, words[j].On - reach);
                            if (score < best) { best = score; after = j; }
                            reach = Math.Max(reach, words[j].Off);
                        }
                    }
                    result.Add(new Phrase(on, words.GetRange(first, after - first).Max(w => w.Off)));
                    first = after;
                }
            }
            return result.OrderBy(p => p.On).ToList();
        }

        double? Centre(int track, double left, double right) {
            var project = DocManager.Inst.ProjectDoc;
            var axis = project.TimeAxis;
            var pitches = project.Parts.OfType<VoicePartDoc>().Where(p => p.TrackNo == track - 1)
                .SelectMany(p => p.Notes.Where(n => axis.TickPosToMsPos(p.Position + n.End) / 1000 > left
                    && axis.TickPosToMsPos(p.Position + n.Position) / 1000 < right).Select(n => n.Tone)).ToList();
            return pitches.Count > 0 ? (pitches.Min() + pitches.Max()) / 2.0 : null;
        }

        public void Update(string plan, double seconds, (double Left, double Right)? sharedWindow = null) {
            if (!active) return;
            updating = true;
            try { UpdateFrame(plan, seconds, sharedWindow); }
            finally { updating = false; }
        }

        void UpdateFrame(string plan, double seconds, (double Left, double Right)? sharedWindow) {
            var f = Fields(plan);
            string Get(string key, string fallback = "") => f.GetValueOrDefault(key, fallback);
            double N(string key, double fallback) => Get(key) is var v && v.Length > 0 ? Number(v) : fallback;
            hostDrawsPlayhead = Get("playhead") == "host";
            playheadMarker?.SetCurrentValue(Control.IsVisibleProperty, markerWasVisible && !hostDrawsPlayhead);
            if (Get("steer") != "1" && roll.ViewModel.NotesViewModel.CurrentPartDoc != null) return;
            trace = Get("trace") == "1";
            roll.ViewModel.NotesViewModel.ShowFinalPitch = trace || showFinalPitch;
            inputHostSeconds = seconds;
            seconds = N("hold", seconds);
            held = Get("hold").Length > 0;
            scrolling = Get("scroll");
            hostSeconds = seconds;
            int track = 1;
            foreach (var entry in Get("switches").Split(',', StringSplitOptions.RemoveEmptyEntries)) {
                var pair = entry.Split(':');
                if (Number(pair[0]) > seconds) break;
                track = int.Parse(pair[1], CultureInfo.InvariantCulture);
            }
            var project = DocManager.Inst.ProjectDoc;
            var axis = project.TimeAxis;
            int tick = axis.MsPosToTickPos(seconds * 1000);
            var vm = roll.ViewModel.NotesViewModel;
            vm.BeginHostFrame(axis.MsPosToNonExactTickPos(seconds * 1000));
            var spans = partSpans.Where(p => project.TryGetPart(p.Part, out var voice) && voice.TrackNo == track - 1).OrderBy(p => p.First).ToList();
            if (spans.Count == 0 || vm.Bounds.Width <= 0) { vm.EndHostFrame(); return; }
            double pixels = vm.Bounds.Width * N("shown", 1);
            double width = Math.Max(1.2, pixels / 320), most = Math.Max(1.2, pixels / 240);
            double left, right;
            double? centre;
            // Under another editor, the host sends the times that editor shows above the roll's edges, so each moment
            // sits under the same moment there and the playheads line up. The roll still centres its own pitches.
            var window = Get("window").Split(':');
            if (sharedWindow.HasValue || window.Length == 2) {
                (left, right) = sharedWindow ?? (Number(window[0]), Number(window[1]));
                centre = Get("scroll") == "phrases" ? Centre(track, left, right) : Centre(track, seconds - 1, seconds + 4);
            } else if (Get("scroll") == "phrases") {
                var lines = Get("lines");
                bool shared = Get("frame").Length > 0;
                if (shared != sharedFrame || frameTrack != track || frameLines != lines || Math.Abs(frameWidth - width) > 0.05) frame = null;
                sharedFrame = shared;
                frameTrack = track; frameLines = lines; frameWidth = width;
                var phrases = Phrases(lines, shared ? null : track, Math.Max(0.2, most - 0.65));
                var next = phrases.FirstOrDefault(p => p.Off + 0.1 > seconds);
                bool inside = frame != null && seconds >= frame.Left && seconds < frame.Right - 0.15;
                if (frame == null || !inside || (next != null && seconds >= next.On - 0.45
                        && frame.PhraseOn != next.On)) {
                    double due = frame != null && seconds >= frame.Right - 0.15 ? frame.Right - 0.15 : seconds;
                    left = due - 0.1;
                    right = left + width;
                    double? phraseOn = null;
                    if (next != null && next.On - due <= 2 && (due >= next.On - 0.45 || next.Off + 0.2 - left <= most)) {
                        phraseOn = next.On;
                        left = Math.Min(next.On - 0.45, due - 0.1);
                        right = left + Math.Min(most, Math.Max(width, next.Off + 0.2 - left));
                    }
                    var after = phrases.FirstOrDefault(p => p.On > (next?.On ?? seconds));
                    frame = new Frame(left, right, Centre(track, left, Math.Min(right - 0.15, after?.On - 0.45 ?? right)), phraseOn);
                }
                left = frame.Left; right = frame.Right; centre = frame.Centre;
            } else {
                double bars = Get("zoom") == "1" && Get("chorus").Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(v => v.Split(':')).Any(v => seconds >= Number(v[0]) && seconds < Number(v[1])) ? 3 : 4;
                double span = bars * N("bar", 2);
                left = axis.TickPosToMsPos((vm.CurrentPartDoc?.Position ?? 0) + vm.TickOffset) / 1000;
                if (Get("scroll") == "smooth" && Get("still") != "1") left = seconds - span * 0.3;
                else if (seconds < left || seconds >= left + span - 0.15) left = seconds - span * 0.05;
                right = left + span;
                centre = Centre(track, seconds - 1, seconds + 4);
            }
            this.window = (left, right);
            double l = axis.MsPosToNonExactTickPos(left * 1000), r = axis.MsPosToNonExactTickPos(right * 1000);
            var shownPart = spans.FirstOrDefault(p => p.First <= tick && tick < p.End)
                ?? spans.FirstOrDefault(p => p.First > tick && p.First < r)
                ?? spans.LastOrDefault(p => p.First <= tick) ?? spans.First();
            EmbeddedHost.ShowPartIn(roll, project.TryGetVoicePart(shownPart.Part, out var showing) ? showing : null, tick, false);
            if (vm.CurrentPartDoc is not { } open) { vm.EndHostFrame(); return; }
            if (Get("pitch") == "1" && centre.HasValue) {
                double middle = N("middle", 0.5);
                if (lower != null || sharedWindow.HasValue) {
                    // A read-only roll with toolbars can be shorter than the editing zoom allows.
                    // NotesCanvas leaves two points between notes. Keep at least one for the note.
                    const double minimumRow = 3, bendRoom = 5;
                    double inset = Math.Min(0.5, minimumRow * bendRoom / vm.Bounds.Height);
                    middle = Math.Clamp(middle, inset, 1 - inset);
                    double room = vm.Bounds.Height * Math.Min(middle, 1 - middle);
                    vm.TrackHeight = Math.Clamp(room / bendRoom, minimumRow, trackHeight);
                }
                vm.TrackOffset = vm.TrackCount - 0.5 - centre.Value - middle * vm.ViewportTracks;
            }
            vm.SetHostViewport(pixels / Math.Max(1, r - l), l - open.Position);
            vm.EndHostFrame();
            playheadHighlight?.SetCurrentValue(Control.IsVisibleProperty, false);
        }

        static string Argb(IBrush? brush) {
            if (brush is not ISolidColorBrush solid) return "00000000";
            var colour = solid.Color;
            return new Color((byte)Math.Round(colour.A * solid.Opacity), colour.R, colour.G, colour.B).ToUInt32().ToString("x8");
        }

        // What the host needs to draw the playhead this roll leaves out: colours as AARRGGBB, and the top of the ruler's
        // marker in editor points.
        object? HostPlayhead(Control origin) => hostDrawsPlayhead ? new {
            line = Argb(ThemeManager.AccentBrush2),
            marker = Argb(playheadMarker?.Fill),
            markerTop = (playheadMarker?.GetVisualParent()?.TranslatePoint(new Point(), origin) ?? new Point()).Y,
        } : null;

        public string Snapshot(Control origin) {
            var vm = roll.ViewModel.NotesViewModel;
            var canvas = roll.GetVisualDescendants().OfType<NotesCanvas>().First();
            var at = canvas.TranslatePoint(new Point(), origin) ?? new Point();
            var axis = DocManager.Inst.ProjectDoc.TimeAxis;
            pitchState.Update(vm.CurrentPartDoc, trace);
            double offset = (vm.CurrentPartDoc?.Position ?? 0) + vm.TickOffset;
            return JsonSerializer.Serialize(new {
                pitchRevision = pitchState.Revision,
                pitch = pitchState.Pending,
                track = (vm.CurrentPartDoc?.TrackNo ?? 0) + 1,
                left = axis.TickPosToMsPos(offset) / 1000,
                right = axis.TickPosToMsPos(offset + vm.ViewportTicks) / 1000,
                low = vm.PointToToneDouble(new Point(0, vm.Bounds.Height)),
                high = vm.PointToToneDouble(new Point()),
                xLeft = at.X, xRight = at.X + vm.Bounds.Width,
                yHigh = at.Y, yLow = at.Y + vm.Bounds.Height,
                playhead = hostSeconds,
                hostInputSeconds = inputHostSeconds,
                playheadX = drawnPlayheadX,
                modelPlayheadX = vm.PlayPosX,
                expectedX = (axis.MsPosToNonExactTickPos(hostSeconds * 1000) - offset) * vm.TickWidth,
                highlightVisible = playheadHighlight?.IsVisible ?? false,
                lineVisible = active && !hostDrawsPlayhead,
                hostPlayhead = HostPlayhead(origin),
                externalViewWrites,
                held, scrolling,
                sequence = ++sequence,
            });
        }

        public void End() {
            if (!active) return;
            Volatile.Write(ref active, false);
            canvas.HostedFrame -= DrawFrame;
            canvas.InvalidateVisual();
            roll.ViewModel.NotesViewModel.PropertyChanged -= ViewChanged;
            roll.ViewModel.NotesViewModel.SetHostPlayPos(null);
            hostDrawsPlayhead = false;
            playheadMarker?.SetCurrentValue(Control.IsVisibleProperty, markerWasVisible);
            playheadLine?.SetCurrentValue(Control.IsVisibleProperty, playheadWasVisible);
            playheadHighlight?.SetCurrentValue(Control.IsVisibleProperty, highlightWasVisible);
            foreach (var restore in restoreChrome) restore();
            restoreChrome.Clear();
            var vm = roll.ViewModel.NotesViewModel;
            if (part is Guid id && vm.PartId != id && DocManager.Inst.ProjectDoc.TryGetVoicePart(id, out var shown)) {
                vm.OnNext(new LoadPartNotification(id, shown.Position), false);
                roll.AttachExpressions();
            }
            vm.ShowFinalPitch = showFinalPitch;
            vm.ShowTips = showTips;
            vm.ShowPhoneme = showPhoneme;
            vm.ShowWaveform = showWaveform;
            vm.TickWidth = tickWidth;
            vm.TrackHeight = trackHeight;
            vm.TickOffset = tickOffset;
            vm.TrackOffset = trackOffset;
        }
    }
}
