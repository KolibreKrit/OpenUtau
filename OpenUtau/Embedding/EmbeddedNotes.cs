using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Execution;
using OpenUtau.Core.WorkGraph;

namespace OpenUtau.App.Embedding {
    /// <summary>
    /// What <see cref="EmbeddedHost"/>'s note entry points work out from a project: which part to show, where
    /// to scroll, and what OpenUtau sings. Kept apart from the host so tests can call it without a native app.
    /// Ticks here are absolute, from the project's start, unless a name says otherwise.
    /// </summary>
    public static class EmbeddedNotes {
        static WorkGraphEngine WorkGraph => AppSession.Current.WorkGraph;

        /// <summary>The track's singer, or null if it has none that is installed.</summary>
        public static Core.Ustx.USinger? InstalledSinger(TrackDoc track) =>
            !string.IsNullOrEmpty(track.SingerId) && SingerManager.Inst.GetSinger(track.SingerId) is { Found: true } singer ? singer : null;

        /// <summary>A track's voice parts, earliest first.</summary>
        public static List<VoicePartDoc> VoiceParts(ProjectDoc project, int trackNo) =>
            project.Parts.OfType<VoicePartDoc>().Where(p => p.TrackNo == trackNo).OrderBy(p => p.Position).ToList();

        /// <summary>The track's voice part under a tick. Where parts overlap it is the first in the project, the
        /// one OpenUtau opens as playback reaches the tick. Otherwise the part that ends last before the tick, or
        /// the first part if they all start after it. Null if the track has no voice part.</summary>
        public static VoicePartDoc? PartAt(ProjectDoc project, int trackNo, int tick) {
            var parts = VoiceParts(project, trackNo);
            return project.Parts.OfType<VoicePartDoc>().FirstOrDefault(p => p.TrackNo == trackNo && p.Position <= tick && tick < p.End)
                ?? parts.Where(p => p.End <= tick).OrderBy(p => p.End).LastOrDefault()
                ?? parts.FirstOrDefault();
        }

        /// <summary>
        /// Finds a track's notes by their start ticks. The part holding the first tick that names a note is the
        /// one shown, and the notes are those of that part starting at any of the ticks, in the part's order.
        /// Notes the ticks name in other parts are left out. Null if no tick names a note.
        /// </summary>
        public static (VoicePartDoc part, List<NoteDoc> notes)? FindNotes(ProjectDoc project, int trackNo, IReadOnlyList<int> ticks) {
            var parts = VoiceParts(project, trackNo);
            foreach (var tick in ticks) {
                var part = parts.FirstOrDefault(p => p.Notes.Any(n => p.Position + n.Position == tick));
                if (part != null) {
                    var wanted = ticks.ToHashSet();
                    return (part, part.Notes.Where(n => wanted.Contains(part.Position + n.Position)).ToList());
                }
            }
            return null;
        }

        /// <summary>
        /// Where to scroll the piano roll to show notes as the app's SynthV script does. Their start sits a
        /// quarter of the way across, or 5% from the left if they take more than 0.7 of the view's width, and
        /// their pitches are centred. Offsets are the piano roll's, in ticks from the part's start and in rows
        /// from the top, clamped to its scroll ranges.
        /// </summary>
        public static (double tickOffset, double trackOffset) Placement(IReadOnlyCollection<NoteDoc> notes,
                double viewportTicks, double viewportTracks, double maxTickOffset, double maxTrackOffset) {
            int start = notes.Min(n => n.Position);
            int end = notes.Max(n => n.End);
            double lead = end - start > 0.7 * viewportTicks ? 0.05 : 0.25;
            double tickOffset = start - lead * viewportTicks;
            // A tone's row is MaxTone - tone - 1 from the top, so the middle of the range is half a row below.
            double middleRow = ViewConstants.MaxTone - (notes.Min(n => n.Tone) + notes.Max(n => n.Tone)) / 2.0 - 0.5;
            double trackOffset = middleRow - viewportTracks / 2;
            return (Math.Clamp(tickOffset, 0, Math.Max(0, maxTickOffset)), Math.Clamp(trackOffset, 0, Math.Max(0, maxTrackOffset)));
        }

        /// <summary>A phoneme with its word's first note, which has it at <see cref="PhonemeDoc.PhonemeIndex"/>.</summary>
        public readonly record struct Sung(PhonemeDoc Phoneme, NoteDoc First);

        /// <summary>
        /// A part's sung phonemes by the note's place in the part. OpenUtau gives a word's phonemes to its first note,
        /// and a word runs on into the + notes after it. Each phoneme goes to the last note of its word starting at or
        /// before the phoneme, so a phoneme sung during a + note is that note's, and one sung before the word's first
        /// note, as a consonant is, belongs to the first note. Notes OpenUtau doesn't phonemize have none.
        /// </summary>
        public static List<Sung>[] PhonemesByNote(VoicePartDoc part, PartNoteLayout layout, IEnumerable<PhonemeDoc> phonemes) {
            var byNote = part.Notes.Select(_ => new List<Sung>()).ToArray();
            foreach (var phoneme in phonemes) {
                // While phonemes are pending, some may still belong to notes since removed.
                if (!layout.TryGetEntry(phoneme.NoteId, out var entry)) {
                    continue;
                }
                int first = entry.IsExtender ? entry.ExtendsIndex : entry.Index;
                int at = first;
                for (int i = first + 1; i < part.Notes.Length && layout.Entries[i].ExtendsIndex == first; ++i) {
                    if (part.Notes[i].Position <= phoneme.Position) {
                        at = i;
                    }
                }
                byNote[at].Add(new Sung(phoneme, part.Notes[first]));
            }
            return byNote;
        }

        /// <summary>As above, for a part of the open project, with the first note of each note's word.</summary>
        public static (List<Sung>[] phonemes, NoteDoc[] words) SungNotes(ProjectDoc project, VoicePartDoc part) {
            var layout = WorkGraph.GetOrBuildNoteLayout(project, part.Id)
                ?? throw new ArgumentException("The project hasn't that part", nameof(part));
            WorkGraph.TryGetLivePhonemes(part.Id, out var live);
            return (PhonemesByNote(part, layout, live == null ? Enumerable.Empty<PhonemeDoc>() : live.Phonemes),
                layout.Entries.Select(e => part.Notes[e.IsExtender ? e.ExtendsIndex : e.Index]).ToArray());
        }

        /// <summary>
        /// What OpenUtau sings, as UTF-8 JSON:
        /// <c>{"pending":false,"tracks":[{"index":0,"name":"Lead","pending":false,"notes":[{"tick":1920,
        /// "duration":480,"word":1920,"tone":60,"lyric":"sing","phonemes":[{"symbol":"s","raw":"s","tick":1900,"rawTick":1910,
        /// "word":1920,"index":0}]}]}]}</c>. Tracks come in project order and notes by start. <c>symbol</c> is what
        /// OpenUtau shows and sings, with any phoneme the user typed over it; <c>raw</c> is what the phonemizer gave.
        /// <c>rawTick</c> is where the phonemizer put it, before any offset, and <c>word</c> and <c>index</c> are its
        /// word's first note, by its start, and its place there, which
        /// <see cref="EmbeddedNoteEdits.OffsetCommands"/> takes. A note's <c>word</c> is the same, as another part's
        /// notes can fall between a word's in this list. A track is pending while OpenUtau phonemizes any of
        /// its parts, when its phonemes may be out of date, and <c>singer</c> says whether it has a voice to sing them.
        /// </summary>
        public static byte[] PhonemesJson(ProjectDoc? project) {
            using var stream = new MemoryStream();
            // Lyrics and phonemes stay readable UTF-8 rather than escaped.
            using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) {
                json.WriteStartObject();
                static bool Pending(VoicePartDoc part) => !WorkGraph.ArePhonemesUpToDate(part.Id);
                var tracks = project == null ? Array.Empty<TrackDoc>() : project.Tracks.ToArray();
                var partsByTrack = tracks.Select((_, i) => VoiceParts(project!, i)).ToList();
                json.WriteBoolean("pending", project == null || partsByTrack.Any(parts => parts.Any(Pending)));
                json.WriteStartArray("tracks");
                for (int i = 0; i < tracks.Length; ++i) {
                    var parts = partsByTrack[i];
                    json.WriteStartObject();
                    json.WriteNumber("index", i);
                    json.WriteString("name", tracks[i].TrackName);
                    json.WriteBoolean("pending", parts.Any(Pending));
                    json.WriteBoolean("singer", InstalledSinger(tracks[i]) != null);
                    json.WriteStartArray("notes");
                    var notes = parts.SelectMany(part => {
                        var (phonemes, words) = SungNotes(project!, part);
                        return part.Notes.Select((note, n) => (part, note, word: words[n], phonemes: phonemes[n]));
                    }).OrderBy(e => e.part.Position + e.note.Position);
                    foreach (var (part, note, word, phonemes) in notes) {
                        json.WriteStartObject();
                        json.WriteNumber("tick", part.Position + note.Position);
                        json.WriteNumber("duration", note.Duration);
                        json.WriteNumber("word", part.Position + word.Position);
                        json.WriteNumber("tone", note.Tone);
                        json.WriteString("lyric", note.Lyric);
                        json.WriteStartArray("phonemes");
                        foreach (var (phoneme, first) in phonemes) {
                            json.WriteStartObject();
                            json.WriteString("symbol", phoneme.Phoneme);
                            json.WriteString("raw", phoneme.RawPhoneme);
                            json.WriteNumber("tick", part.Position + phoneme.Position);
                            json.WriteNumber("rawTick", part.Position + phoneme.RawPosition);
                            json.WriteNumber("word", part.Position + first.Position);
                            json.WriteNumber("index", phoneme.PhonemeIndex);
                            json.WriteEndObject();
                        }
                        json.WriteEndArray();
                        json.WriteEndObject();
                    }
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            return stream.ToArray();
        }
    }
}
