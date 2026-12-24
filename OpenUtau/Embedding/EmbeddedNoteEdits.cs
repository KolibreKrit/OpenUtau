using System;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Immutable;
using OpenUtau.Core;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using YamlDotNet.Core;
namespace OpenUtau.App.Embedding {
    public static class EmbeddedNoteEdits {
        public static string Id(VoicePartDoc part) => part.Id.ToString();
        static VoicePartDoc? PartWithId(ProjectDoc project, string id) =>
            Guid.TryParse(id, out var parsed) && project.TryGetVoicePart(parsed, out var part) ? part : null;
        // A note's state is everything the .ustx keeps of it but its own ID, so a note put back or copied reads as the
        // one it came from.
        static string StateOf(NoteDoc note) {
            var text = Yaml.DefaultSerializer.Serialize(MutableProjectBridge.ToMutable(note));
            return text.StartsWith("id:", StringComparison.Ordinal) ? text[(text.IndexOf('\n') + 1)..] : text;
        }
        static readonly JsonSerializerOptions skipNull = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        // With states, each note also gives its whole state as text an edit can bring it back from. It's kept apart as a
        // snapshot can be read often and most readers want only timing and words.
        public static string Read(ProjectDoc project, int track, int from, int to, Func<Guid, bool>? selected = null, bool states = false) =>
            JsonSerializer.Serialize(EmbeddedNotes.VoiceParts(project, track).SelectMany((part, reference) => {
                var phonemes = EmbeddedNotes.SungNotes(project, part).phonemes;
                return part.Notes.Select((note, index) => new {
                    track, reference, group = Id(part), offset = part.Position, index,
                    position = note.Position, duration = note.Duration, tone = note.Tone, lyric = note.Lyric,
                    selected = selected?.Invoke(note.Id) ?? false,
                    sung = string.Join(" ", phonemes[index].Select(p => p.Phoneme.Phoneme)),
                    state = states ? StateOf(note) : null,
                    tuned = states ? Tuned(note) : (bool?)null
                });
            }).Where(n => n.offset + n.position >= from && n.offset + n.position < to), skipNull);
        // With states, each part of that track also gives its pitch deviation curve, which a pitch span can bring back, and
        // whether someone changed the curve since the host's import or edits.
        public static string Snapshot(ProjectDoc project, Func<Guid, bool>? selected = null, int? statesOf = null) => JsonSerializer.Serialize(new {
            tracks = project.Tracks.Select(t => t.TrackName),
            references = Enumerable.Range(0, project.Tracks.Length).SelectMany(track =>
                EmbeddedNotes.VoiceParts(project, track).Select((part, reference) => new {
                    track, reference, group = Id(part), offset = part.Position, muted = project.Tracks[track].Mute,
                    pitch = track == statesOf ? PitchOf(part) : null
                })),
            notes = Enumerable.Range(0, project.Tracks.Length).SelectMany(track =>
                JsonSerializer.Deserialize<JsonElement[]>(Read(project, track, 0, int.MaxValue, selected, track == statesOf))!)
        }, skipNull);
        public sealed record PhonemeOffset(int note, int index, int offset);
        public sealed record PhonemeOffsets(int track, PhonemeOffset[] phonemes);
        /// <summary>The commands that give phonemes of a track these offsets from where the phonemizer puts them. A
        /// request reads <c>{"track":0,"phonemes":[{"note":1920,"index":0,"offset":-30}]}</c>, with each phoneme's word's
        /// first note by its start, and its place there, as <see cref="EmbeddedNotes.PhonemesJson"/> gives them. Nothing
        /// when the request isn't that, or a note isn't the track's.</summary>
        public static List<PhonemeOffsetCommand>? OffsetCommands(ProjectDoc project, string request) {
            PhonemeOffsets? offsets;
            try { offsets = JsonSerializer.Deserialize<PhonemeOffsets>(request); }
            catch (JsonException) { return null; }
            if (offsets?.phonemes == null) return null;
            var words = new Dictionary<int, (Guid part, Guid note)>();
            foreach (var part in EmbeddedNotes.VoiceParts(project, offsets.track)) {
                var firsts = EmbeddedNotes.SungNotes(project, part).words;
                foreach (var (note, first) in part.Notes.Zip(firsts)) {
                    if (note.Id == first.Id) words.TryAdd(part.Position + note.Position, (part.Id, note.Id));
                }
            }
            var commands = new List<PhonemeOffsetCommand>();
            foreach (var phoneme in offsets.phonemes) {
                if (phoneme.index < 0 || !words.TryGetValue(phoneme.note, out var word)) return null;
                commands.Add(new PhonemeOffsetCommand(word.part, word.note, phoneme.index, phoneme.offset));
            }
            return commands;
        }
        static (int[] xs, int[] ys) PitchCurve(VoicePartDoc part) {
            var curve = part.FindCurve(Core.Format.Ustx.PITD);
            return curve == null || curve.Xs.IsDefault ? (Array.Empty<int>(), Array.Empty<int>()) : (curve.Xs.ToArray(), curve.Ys.ToArray());
        }
        static object PitchOf(VoicePartDoc part) {
            var (xs, ys) = PitchCurve(part);
            return new { xs, ys, drawn = !HostsPitch(part, xs, ys) };
        }
        // Whether a part's curve is the one the host's import or edits left, or has no points, so nothing drawn on it.
        static bool HostsPitch(VoicePartDoc part, IReadOnlyList<int> xs, IReadOnlyList<int> ys)
            => xs.Count == 0 || part.HostPitch == PitchMark(xs, ys);
        // A part's pitch deviation curve as VoicePartDoc.HostPitch marks it.
        static string PitchMark(IReadOnlyList<int> xs, IReadOnlyList<int> ys) {
            var mark = 14695981039346656037UL;
            foreach (var value in xs.Prepend(xs.Count).Concat(ys)) {
                foreach (var b in BitConverter.GetBytes(value)) mark = (mark ^ b) * 1099511628211UL;
            }
            return mark.ToString("x16");
        }
        // The SVP importer gives the host's notes transitions of 40 ms either side of their start, as a new note has by
        // default, and no vibrato. A note with other pitch points or with vibrato was tuned since. A snapped note's first
        // point starts at the previous note's tone, whatever it's stored with.
        static bool Tuned(NoteDoc note) => note.Vibrato.Length > 0 || !note.Pitch.SnapFirst || note.Pitch.Data.Length != 2
            || note.Pitch.Data.Zip(new[] { -40f, 40f }).Select((p, i) => p.First.X != p.Second || (i > 0 && p.First.Y != 0)
                || p.First.Shape != PitchPointShape.io).Any(changed => changed);
        /// <summary>Gives each voice part of a project imported for the host the mark of its pitch curve.</summary>
        public static ProjectDoc MarkPitch(ProjectDoc project) => project with {
            Parts = project.Parts.Select(part => part is VoicePartDoc voice
                ? voice with { HostPitch = PitchMark(PitchCurve(voice).xs, PitchCurve(voice).ys) } : part).ToImmutableArray()
        };
        // The host's change to a part's curve also moves the part's mark of it, if the part had the host's curve or none.
        sealed class HostPitchCommand : MergedSetCurveCommand {
            readonly string? mark;
            public HostPitchCommand(VoicePartDoc part, int[] xs, int[] ys) : base(part.Id, Core.Format.Ustx.PITD, xs, ys) {
                var (oldXs, oldYs) = PitchCurve(part);
                mark = HostsPitch(part, oldXs, oldYs) ? PitchMark(xs, ys) : part.HostPitch;
            }
            public override ProjectDoc Reduce(ProjectDoc doc) =>
                ProjectDocReducers.UpdateVoicePart(base.Reduce(doc), PartId, part => part with { HostPitch = mark });
        }
        public sealed record Value(int position, int duration, int tone, string lyric, string phonemes = "", string group = "", int offset = 0, int from = 0, string? state = null);
        // The part's pitch deviation from one of its ticks to another, both included, becomes these points, in ticks from the
        // part's start and cents.
        public sealed record PitchSpan(int from, int to, int[] xs, int[] ys);
        public sealed record Edit(int track, string group, int offset, Value[] before, Value[] after, Value[]? source, PitchSpan[]? pitch = null);
        static bool Whole(PitchSpan? span) => span?.xs != null && span.ys != null && span.from <= span.to && span.xs.Length == span.ys.Length
            && span.xs.All(x => x >= span.from && x <= span.to) && span.xs.Zip(span.xs.Skip(1)).All(p => p.First < p.Second);
        static HostPitchCommand? PitchCommand(ProjectDoc project, VoicePartDoc part, PitchSpan[] spans) {
            if (spans.Length == 0 || !project.TryGetExpression(Core.Format.Ustx.PITD, out var limits)) return null;
            var (xs, ys) = PitchCurve(part);
            var points = xs.Zip(ys, (x, y) => (x, y)).ToList();
            foreach (var span in spans) points = Replaced(points, span, limits);
            return new HostPitchCommand(part, points.Select(p => p.x).ToArray(), points.Select(p => p.y).ToArray());
        }
        // The curve interpolates between its points, and holds its default value before the first and after the last. Where
        // the span's points would change that outside the span, points just outside it keep the old curve's values, in whole
        // cents, so a slope across the span's edge can round a cent the other way there. Only those points are added, so a
        // span that puts back the old points between the nearest ones outside it adds none.
        static List<(int x, int y)> Replaced(List<(int x, int y)> points, PitchSpan span, ExpressionDescriptorDoc limits) {
            var old = new CurveDoc(limits.Abbr, points.Select(p => p.x).ToImmutableArray(), points.Select(p => p.y).ToImmutableArray());
            var next = points.Where(p => p.x < span.from || p.x > span.to)
                .Concat(span.xs.Zip(span.ys, (x, y) => (x, Math.Clamp(y, (int)limits.Min, (int)limits.Max)))).OrderBy(p => p.x).ToList();
            bool same(int a, int b) => a < 0 ? b < 0 : b >= 0 && points[a] == next[b];
            var anchors = new List<int>();
            var left = points.FindLastIndex(p => p.x < span.from);
            var after = points.FindIndex(p => p.x >= span.from);
            if (left >= 0 && points[left].x < span.from - 1 && !same(after, next.FindIndex(p => p.x >= span.from))) {
                if (after < 0) anchors.Add(points[left].x + 1);
                anchors.Add(span.from - 1);
            }
            var right = points.FindIndex(p => p.x > span.to);
            var before = points.FindLastIndex(p => p.x <= span.to);
            if (right >= 0 && points[right].x > span.to + 1 && !same(before, next.FindLastIndex(p => p.x <= span.to))) {
                anchors.Add(span.to + 1);
                if (before < 0) anchors.Add(points[right].x - 1);
            }
            return next.Concat(anchors.Distinct().Select(x => (x, old.Sample(x, limits.DefaultValue)))).OrderBy(p => p.x).ToList();
        }
        // What a note's state must have for a note to come of it.
        static bool Whole(UNote? note) => note?.pitch?.data != null && note.pitch.data.Count > 0 && !note.pitch.data.Contains(null!)
            && note.vibrato != null && note.phonemeOverrides != null && !note.phonemeOverrides.Contains(null!)
            && note.phonemeExpressions != null && note.phonemeExpressions.All(e => e?.abbr != null);
        public static string Apply(ProjectDoc project, string edits) {
            Edit[]? batch;
            try { batch = JsonSerializer.Deserialize<Edit[]>(edits); }
            catch (JsonException) { return "bad-request"; }
            if (batch == null || batch.Length == 0 || batch.Length > 256) return "bad-request";
            var plans = new List<(Guid part, List<Guid> before, List<NoteDoc> after, PitchSpan[] pitch)>();
            var used = new HashSet<Guid>();
            bool same(NoteDoc note, Value value) => note.Position == value.position && note.Duration == value.duration
                && note.Tone == value.tone && note.Lyric == value.lyric && string.IsNullOrEmpty(value.phonemes);
            foreach (var edit in batch) {
                var part = PartWithId(project, edit.group);
                if (part == null || part.TrackNo != edit.track || part.Position != edit.offset) return "changed";
                if (edit.before == null || edit.after == null || edit.before.Length > 4096 || edit.after.Length > 4096
                    || edit.pitch?.All(Whole) == false) return "bad-request";
                var before = new List<NoteDoc>();
                foreach (var value in edit.before) {
                    var found = part.Notes.Where(n => same(n, value)).ToList();
                    if (found.Count != 1 || !used.Add(found[0].Id)) return "changed";
                    before.Add(found[0]);
                }
                foreach (var value in edit.source ?? Array.Empty<Value>()) {
                    var sourcePart = PartWithId(project, value.group);
                    if (sourcePart == null || sourcePart.Position != value.offset || sourcePart.Notes.Count(n => same(n, value)) != 1) return "changed";
                }
                var after = new List<NoteDoc>();
                for (var i = 0; i < edit.after.Length; ++i) {
                    var value = edit.after[i];
                    if (value.position < 0 || value.duration <= 0 || value.tone < 0 || value.tone > 127
                        || string.IsNullOrWhiteSpace(value.lyric) || value.lyric.Length > 1024
                        || !string.IsNullOrEmpty(value.phonemes) || (long)value.position + value.duration > int.MaxValue) return "bad-request";
                    // state brings back a note the app kept, and from names one of before to copy. With neither it's a new note.
                    // A note keeps its ID through an edit, and AddNoteCommand gives further copies of it their own.
                    NoteDoc note;
                    if (value.state != null) {
                        UNote? kept;
                        try { kept = Yaml.DefaultDeserializer.Deserialize<UNote>(value.state); }
                        catch (YamlException) { return "bad-request"; }
                        if (!Whole(kept)) return "bad-request";
                        note = MutableProjectBridge.FromMutable(kept!);
                        note = note with { PhonemeExpressions = note.PhonemeExpressions
                            .Where(e => project.TryGetTrackExpression(part.TrackNo, e.Abbr, out _)).ToImmutableArray() };
                    } else {
                        note = value.from >= 0 && value.from < before.Count ? before[value.from]
                            : NoteDoc.CreateDefault(value.tone, value.position, value.duration) with { Vibrato = VibratoDoc.CreateDefault(0) };
                    }
                    note = note with { Position = value.position, Duration = value.duration, Tone = value.tone, Lyric = value.lyric };
                    if (part.Notes.Any(n => !before.Contains(n) && n.Position < note.End && note.Position < n.End)
                        || after.Any(n => n.Position < note.End && note.Position < n.End)) return "occupied";
                    after.Add(note);
                }
                plans.Add((part.Id, before.Select(n => n.Id).ToList(), after.OrderBy(n => n.Position).ToList(), edit.pitch ?? Array.Empty<PitchSpan>()));
            }
            foreach (var together in plans.GroupBy(p => p.part)) {
                var notes = together.SelectMany(p => p.after).OrderBy(n => n.Position).ToArray();
                for (var i = 1; i < notes.Length; ++i) {
                    if (notes[i].Position < notes[i - 1].End) return "occupied";
                }
            }
            DocManager.Inst.StartUndoGroup("command.note.lyric");
            try {
                foreach (var (part, before, after, pitch) in plans) {
                    if (before.Count > 0) DocManager.Inst.ExecuteCmd(new RemoveNoteCommand(part, before));
                    if (after.Count > 0) DocManager.Inst.ExecuteCmd(new AddNoteCommand(part, after));
                    // The part as the edits before this one left it.
                    var edited = DocManager.Inst.ProjectDoc;
                    if (edited.TryGetVoicePart(part, out var voice) && PitchCommand(edited, voice, pitch) is { } curve) DocManager.Inst.ExecuteCmd(curve);
                }
            } finally { DocManager.Inst.EndUndoGroup(); }
            return "ok";
        }
    }
}
