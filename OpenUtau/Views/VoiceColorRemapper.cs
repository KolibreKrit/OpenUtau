using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views {
    /// <summary>
    /// Offers to remap a track's voice colors, and imported DiffSinger vocal modes, when a
    /// <see cref="VoiceColorRemappingNotification"/> asks: after an import, after a singer change, or when the user
    /// asks. Its dialogs are owned by the window that <c>owner</c> gives as each one opens, so a host without
    /// <see cref="MainWindow"/> can remap too. Such a host's dialogs may block nothing, so while one is open the
    /// project can be replaced, the track can change singer again and other edits can be made. A mapping therefore
    /// applies only while its project and its track's singer are still the ones it was asked for, each in an undo
    /// group of its own once its dialog has closed, and a new remap of a track closes the one it supersedes.
    /// </summary>
    public class VoiceColorRemapper {
        // What a mapping was asked for: the opened project, and a track with its singer then.
        readonly record struct Asked(int Project, Guid Track, string SingerId);

        readonly Func<Window> owner;
        readonly List<(Guid track, Window dialog)> pending = new List<(Guid, Window)>();
        // Tells apart projects opened from the same file, which share their ids.
        int project;

        public VoiceColorRemapper(Func<Window> owner) {
            this.owner = owner;
        }

        /// <summary>Closes the dialogs still open when the project they were asked for is replaced, and drops the
        /// tracks still to be asked about. Closing one applies nothing.</summary>
        public void DismissPending() {
            project++;
            foreach (var (_, dialog) in pending.ToArray()) {
                dialog.Close();
            }
        }

        // Closes the dialogs still open for a track, which a new remap of it supersedes.
        void Dismiss(Guid track) {
            foreach (var (_, dialog) in pending.Where(p => p.track == track).ToArray()) {
                dialog.Close();
            }
        }

        // Shows a mapping dialog for a track, kept in pending until it closes.
        Task Show(Guid track, Window dialog) {
            var entry = (track, dialog);
            pending.Add(entry);
            dialog.Closed += (_, _) => pending.Remove(entry);
            return dialog.ShowDialog(owner());
        }

        Asked Ask(TrackDoc track) => new Asked(project, track.Id, track.SingerId ?? string.Empty);

        // Whether a mapping asked for this project and this singer of the track still applies.
        bool Current(Asked asked) => asked.Project == project
            && DocManager.Inst.ProjectDoc.TryGetTrack(asked.Track, out var track)
            && (track.SingerId ?? string.Empty) == asked.SingerId;

        // The track's singer, loaded, if it has one that is installed.
        static USinger? LoadedSinger(TrackDoc track) {
            var singer = !string.IsNullOrEmpty(track.SingerId) ? SingerManager.Inst.GetSinger(track.SingerId) : null;
            if (singer?.Found != true) {
                return null;
            }
            singer.EnsureLoaded();
            return singer.Loaded ? singer : null;
        }

        static string[] ColorNames(TrackDoc track) =>
            track.VoiceColorNames.Length > 0 ? track.VoiceColorNames.ToArray() : new[] { "" };

        static string[] SingerColors(TrackDoc track) => LoadedSinger(track) is { } singer
            ? singer.Subbanks.Select(s => s.Color).Distinct().OrderBy(c => c).ToArray()
            : Array.Empty<string>();

        // Records the singer's voice colors on the track, and gives both when the old ones need a mapping to them.
        static bool TryValidate(TrackDoc track, out string[] oldColors, out string[] newColors) {
            oldColors = ColorNames(track);
            newColors = SingerColors(track);
            if (newColors.Length == 0 || oldColors.SequenceEqual(newColors)) {
                return false;
            }
            var names = ImmutableArray.Create(newColors);
            DocManager.Inst.ApplyTransientDocEdit(
                doc => ProjectDocReducers.UpdateTrack(doc, track.Id, t => t with { VoiceColorNames = names }),
                notify: false);
            return oldColors.Length > 1;
        }

        public void Handle(VoiceColorRemappingNotification voicecolorNotif) {
            var tracks = DocManager.Inst.ProjectDoc.Tracks;
            if (voicecolorNotif.TrackNo < 0 || tracks.Length <= voicecolorNotif.TrackNo) {
                // Verify whether remapping is required when the voice color lineup changes
                ValidateTracksVoiceColor();
            } else {
                var track = tracks[voicecolorNotif.TrackNo];
                Dismiss(track.Id);
                if (!voicecolorNotif.Validate) {
                    // When the user intentionally invokes remapping
                    var colors = SingerColors(track);
                    if (colors.Length == 0) {
                        MessageBox.Show(owner(), ThemeManager.GetString("dialogs.voicecolorremapping.error"), ThemeManager.GetString("errors.caption"), MessageBox.MessageBoxButtons.Ok);
                    } else {
                        VoiceColorRemapping(track, ColorNames(track), colors, true);
                    }
                } else if (TryValidate(track, out var oldColors, out var newColors)) { // Verify whether remapping is required when the singer is changed
                    VoiceColorRemapping(track, oldColors, newColors);
                }
                _ = RemapImportedVocalModesAsync(track);
            }
        }

        /// <summary>
        /// Remaps voice colors, and imported DiffSinger vocal modes, of every track after an import
        /// or after a singer change. Each accepted mapping is an undo step of its own.
        /// </summary>
        public async void ValidateTracksVoiceColor() {
            foreach (var asked in DocManager.Inst.ProjectDoc.Tracks.Select(Ask).ToArray()) {
                if (Current(asked) && DocManager.Inst.ProjectDoc.TryGetTrack(asked.Track, out var track)
                    && TryValidate(track, out var oldColors, out var newColors)) {
                    await VoiceColorRemappingAsync(track, oldColors, newColors);
                }
                if (Current(asked) && DocManager.Inst.ProjectDoc.TryGetTrack(asked.Track, out track)) {
                    await RemapImportedVocalModesAsync(track);
                }
            }
        }

        /// <summary>
        /// Offers to copy the curves of vocal modes that came in with an imported project onto
        /// DiffSinger voice color curves, so the modes keep working on the current singer.
        /// </summary>
        async Task RemapImportedVocalModesAsync(TrackDoc track) {
            if (LoadedSinger(track) is not { SingerType: USingerType.DiffSinger } singer) return;
            // A DiffSinger voicebank that declares no subbanks has no voice color to remap onto,
            // so there is nothing to ask the user about.
            var colors = singer.Subbanks.Select(s => s.Color).ToArray();
            if (colors.Length == 0) return;
            var doc = DocManager.Inst.ProjectDoc;
            var parts = doc.Parts.OfType<VoicePartDoc>().Where(p => p.TrackNo == track.TrackNo).ToArray();
            var renderer = Core.Render.Renderers.ResolveRenderer(track);
            var modeAbbrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in parts) {
                foreach (var curve in part.Curves) {
                    if (curve.IsEmpty || !doc.TryGetTrackExpression(track.TrackNo, curve.Abbr, out var desc)) {
                        continue;
                    }
                    if (!TrackDoc.IsImportedVocalModeCurve(desc, renderer)) {
                        continue;
                    }
                    if (desc.Type == UExpressionType.Curve && !string.IsNullOrWhiteSpace(desc.Name)) {
                        modeAbbrs.TryAdd(desc.Name, curve.Abbr);
                    }
                }
            }
            var modes = modeAbbrs.Keys.ToArray();
            if (modes.Length == 0) return;
            var asked = Ask(track);
            var oldModes = new[] { "" }.Concat(modes).ToArray();
            var dialog = new VoiceColorMappingDialog { DataContext = new VoiceColorMappingViewModel(oldModes, colors, track.TrackName) };
            await Show(track.Id, dialog);
            if (!dialog.Apply || !Current(asked)) return;

            // SelectedIndex 0 is "(Default)", which leaves the imported curve untouched, so only rows
            // mapped to an actual voice color are copied.
            var mappings = ((VoiceColorMappingViewModel)dialog.DataContext).ColorMappings
                .Where(m => m.OldIndex > 0 && m.SelectedIndex > 0)
                .ToList();
            if (mappings.Count == 0) return;

            DocManager.Inst.ExecuteDocEdit(current => {
                var next = current;
                foreach (var mapping in mappings) {
                    var sourceName = modes[mapping.OldIndex - 1];
                    if (!modeAbbrs.TryGetValue(sourceName, out var sourceAbbr)) continue;
                    string targetAbbr = $"cl{mapping.SelectedIndex + 1:D2}";
                    if (!next.TryGetExpression(targetAbbr, out _)) {
                        var targetDesc = new ExpressionDescriptorDoc(
                            Name: $"voice color {colors[mapping.SelectedIndex]}",
                            Abbr: targetAbbr,
                            Type: UExpressionType.Curve,
                            Min: 0,
                            Max: 100,
                            DefaultValue: 0,
                            CustomDefaultValue: 0,
                            IsFlag: false,
                            Flag: string.Empty,
                            Options: ImmutableArray<string>.Empty,
                            SkipOutputIfDefault: false);
                        next = next with {
                            Expressions = next.Expressions.Add(new KeyValuePair<string, ExpressionDescriptorDoc>(targetAbbr, targetDesc)),
                        };
                    }
                    foreach (var p in parts) {
                        next = ProjectDocReducers.UpdateVoicePart(next, p.Id, vp => {
                            var source = vp.FindCurve(sourceAbbr);
                            // A curve already drawn for the color stays; an empty one takes the copy.
                            if (source == null || vp.FindCurve(targetAbbr) is { IsEmpty: false }) return vp;
                            var remappedYs = ImmutableArray.CreateBuilder<int>(source.Ys.Length);
                            for (int i = 0; i < source.Ys.Length; i++) {
                                int y = source.Ys[i];
                                remappedYs.Add(Math.Clamp(y <= 1 ? y * 100 : y, 0, 100));
                            }
                            return vp.WithCurve(new CurveDoc(targetAbbr, source.Xs, remappedYs.MoveToImmutable()));
                        });
                    }
                }
                return next;
            }, nameKey: "command.track.remapvc");
        }

        async Task VoiceColorRemappingAsync(TrackDoc track, string[] oldColors, string[] newColors) {
            if (PartsWithNotes(track.Id).Length == 0) {
                return;
            }
            var asked = Ask(track);
            var vm = new VoiceColorMappingViewModel(oldColors, newColors, track.TrackName);
            var dialog = new VoiceColorMappingDialog { DataContext = vm };
            await Show(track.Id, dialog);
            if (dialog.Apply && Current(asked)) {
                SetVoiceColorRemapping(track.Id, vm);
            }
        }

        void VoiceColorRemapping(TrackDoc track, string[] oldColors, string[] newColors, bool manually = false) {
            if (PartsWithNotes(track.Id).Length > 0) {
                var asked = Ask(track);
                var vm = new VoiceColorMappingViewModel(oldColors, newColors, track.TrackName);
                var dialog = new VoiceColorMappingDialog { DataContext = vm };
                dialog.onFinish = () => {
                    if (Current(asked)) {
                        SetVoiceColorRemapping(track.Id, vm);
                    }
                };
                _ = Show(track.Id, dialog);
            } else if (manually) {
                MessageBox.Show(owner(), ThemeManager.GetString("lyrics.nonote"), ThemeManager.GetString("errors.caption"), MessageBox.MessageBoxButtons.Ok);
            }
        }

        static VoicePartDoc[] PartsWithNotes(Guid trackId) {
            var doc = DocManager.Inst.ProjectDoc;
            return doc.TryGetTrack(trackId, out var track)
                ? doc.Parts.OfType<VoicePartDoc>().Where(part => part.TrackNo == track.TrackNo && part.Notes.Length > 0).ToArray()
                : Array.Empty<VoicePartDoc>();
        }

        // Applies a mapping to the track as it is now, as an undo step of its own.
        static void SetVoiceColorRemapping(Guid trackId, VoiceColorMappingViewModel vm) {
            var doc = DocManager.Inst.ProjectDoc;
            if (!doc.TryGetTrack(trackId, out var track)) {
                return;
            }
            var workGraph = Core.Execution.AppSession.Current.WorkGraph;
            DocManager.Inst.StartUndoGroup("command.track.remapvc");
            try {
                foreach (var part in PartsWithNotes(trackId)) {
                    if (!workGraph.TryGetLivePhonemes(part.Id, out var live)) {
                        continue;
                    }
                    var layout = workGraph.GetOrBuildNoteLayout(doc, part.Id);
                    foreach (var phoneme in live.Phonemes) {
                        var leadingNoteId = layout?.ResolveLeadingNote(part, phoneme.NoteId)?.Id ?? phoneme.NoteId;
                        var (color, _) = phoneme.GetExpression(doc, track, part, layout, Ustx.CLR);
                        var mapping = vm.ColorMappings.FirstOrDefault(m => m.OldIndex == color);
                        if (mapping != null && mapping.OldIndex == mapping.SelectedIndex) {
                            continue;
                        }
                        float? value = mapping == null || mapping.SelectedIndex == 0 ? null : mapping.SelectedIndex;
                        DocManager.Inst.ExecuteCmd(new SetPhonemeExpressionCommand(part.Id, leadingNoteId, phoneme.PhonemeIndex, Ustx.CLR, value));
                    }
                }
            } finally {
                DocManager.Inst.EndUndoGroup();
            }
        }
    }
}
