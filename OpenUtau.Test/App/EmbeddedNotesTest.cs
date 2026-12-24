using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Text.Json;
using OpenUtau.App.Embedding;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.WorkGraph;
using Xunit;

namespace OpenUtau.Test.App {
    [Collection(RenderSingletonCollection.Name)]
    public class EmbeddedNotesTest : IDisposable {
        static WorkGraphEngine WorkGraph => AppSession.Current.WorkGraph;

        public void Dispose() => WorkGraph.ClearAll();

        static UNote Note(int position, int duration, int tone, string lyric) {
            var note = UNote.Create();
            note.position = position;
            note.duration = duration;
            note.tone = tone;
            note.lyric = lyric;
            return note;
        }

        // OpenUtau gives a word's phonemes to its first note.
        static PhonemeDoc Phoneme(UNote word, int position, string raw, string sung = null, int index = 0, int? rawPosition = null) =>
            new PhonemeDoc(word.Id, 0, index, sung ?? raw, sung ?? raw, position, 0, 0, 0, 0, 0, 0, 0, false, null,
                RawPosition: rawPosition ?? position, RawPhoneme: raw);

        static ProjectDoc Doc(UProject project) => MutableProjectBridge.FromMutable(project);

        // The project, with these as the phonemes its parts sing.
        static ProjectDoc Sung(UProject project, params (UVoicePart part, PhonemeDoc[] phonemes)[] sung) {
            foreach (var part in project.parts.OfType<UVoicePart>()) {
                WorkGraph.GetOrCreatePartState(part.Id);
            }
            foreach (var (part, phonemes) in sung) {
                WorkGraph.PublishLivePhonemes(part.Id, new LivePhonemeSnapshot(part.Id, phonemes.ToImmutableArray()));
            }
            return Doc(project);
        }

        static UVoicePart Part(UProject project, int trackNo, int position, int duration, params UNote[] notes) {
            var part = new UVoicePart { trackNo = trackNo, position = position, duration = duration };
            foreach (var note in notes) {
                part.notes.Add(note);
            }
            project.parts.Add(part);
            return part;
        }

        static UProject Project(params string[] tracks) {
            var project = new UProject();
            project.tracks.Clear();
            foreach (var name in tracks) {
                project.tracks.Add(new UTrack(name));
            }
            return project;
        }

        [Fact]
        public void PhonemesJsonGivesWhatAPhonemesOffsetNeeds() {
            var project = Project("Lead");
            var word = Note(480, 240, 60, "sing");
            var part = Part(project, 0, 960, 1920, word);
            var sung = Sung(project, (part, new[] { Phoneme(word, 450, "s", index: 2, rawPosition: 470) }));
            using var read = JsonDocument.Parse(EmbeddedNotes.PhonemesJson(sung));
            var track = read.RootElement.GetProperty("tracks")[0];
            var given = track.GetProperty("notes")[0].GetProperty("phonemes")[0];
            Assert.Equal(1410, given.GetProperty("tick").GetInt32());
            Assert.Equal(1430, given.GetProperty("rawTick").GetInt32());
            Assert.Equal(1440, given.GetProperty("word").GetInt32());
            Assert.Equal(2, given.GetProperty("index").GetInt32());
            Assert.False(track.GetProperty("singer").GetBoolean());
        }

        [Fact]
        public void PhonemesJsonGivesEachNotesWord() {
            var project = Project("Lead");
            var la = Note(0, 480, 60, "la");
            var plus = Note(480, 480, 62, "+");
            Part(project, 0, 480, 960, la, plus);
            Part(project, 0, 720, 240, Note(0, 120, 64, "oh"));
            using var read = JsonDocument.Parse(EmbeddedNotes.PhonemesJson(Doc(project)));
            var notes = read.RootElement.GetProperty("tracks")[0].GetProperty("notes").EnumerateArray()
                .Select(note => (note.GetProperty("tick").GetInt32(), note.GetProperty("word").GetInt32()));
            Assert.Equal(new[] { (480, 480), (720, 720), (960, 480) }, notes);
        }

        [Fact]
        public void PartAtTakesThePartUnderTheTickOrTheLastBefore() {
            var project = Project("Lead", "Harmony");
            var first = Part(project, 0, 960, 960);
            var second = Part(project, 0, 3840, 1920);
            var other = Part(project, 1, 0, 9600);
            Guid? At(int trackNo, int tick) => EmbeddedNotes.PartAt(Doc(project), trackNo, tick)?.Id;

            Assert.Equal(second.Id, At(0, 4000));
            Assert.Equal(first.Id, At(0, 960));
            // Between parts, and past the last, the part that ended last before the tick.
            Assert.Equal(first.Id, At(0, 2500));
            Assert.Equal(second.Id, At(0, 20000));
            // Before every part, the first.
            Assert.Equal(first.Id, At(0, 100));
            Assert.Equal(other.Id, At(1, 4000));
            Assert.Null(At(2, 0));

            // Where parts overlap, the first in the project, as OpenUtau's playback picks, even if it starts earlier.
            var overlapping = Part(project, 0, 4800, 1920);
            Assert.Equal(second.Id, At(0, 5000));
            Assert.Equal(overlapping.Id, At(0, 6000));
        }

        [Fact]
        public void FindNotesShowsThePartOfTheFirstNoteFound() {
            var project = Project("Lead", "Harmony");
            var a = Note(0, 480, 60, "a");
            var b = Note(480, 480, 62, "b");
            var c = Note(480, 480, 64, "c");
            var d = Note(960, 480, 65, "d");
            Part(project, 0, 0, 1920, a, b);
            var second = Part(project, 0, 3840, 1920, c, d);
            Part(project, 1, 3840, 1920, Note(480, 480, 60, "other"));

            // 999 names no note; 4800 is d and comes first; 480 is b, in the other part, so it's left out.
            var found = EmbeddedNotes.FindNotes(Doc(project), 0, new[] { 999, 4800, 480, 4320 });
            Assert.NotNull(found);
            Assert.Equal(second.Id, found.Value.part.Id);
            Assert.Equal(new[] { c.Id, d.Id }, found.Value.notes.Select(n => n.Id));

            Assert.Null(EmbeddedNotes.FindNotes(Doc(project), 0, new[] { 1, 2 }));
            Assert.Null(EmbeddedNotes.FindNotes(Doc(project), 0, new int[0]));
            Assert.Null(EmbeddedNotes.FindNotes(Doc(project), 5, new[] { 0 }));
        }

        // OpenUtau's top tone, ViewConstants.MaxTone, which tests can't see.
        const int maxTone = 12 * 11;

        static NoteDoc[] Docs(params UNote[] notes) => notes.Select(MutableProjectBridge.FromMutable).ToArray();

        [Fact]
        public void PlacementPutsNotesAQuarterAcrossWithPitchesCentred() {
            var notes = Docs( Note(1920, 240, 60, "a"), Note(2160, 240, 64, "b"));
            var (tickOffset, trackOffset) = EmbeddedNotes.Placement(notes, 1920, 20, 100000, 1000);
            Assert.Equal(1920 - 480, tickOffset);
            // Tones 60 to 64 have their middle at 62, row MaxTone - 63 from the top, centred in 20 rows.
            Assert.Equal(maxTone - 62 - 0.5 - 10, trackOffset);
        }

        [Fact]
        public void PlacementPutsWideNotesNearTheLeftAndStaysInRange() {
            var wide = Docs( Note(1920, 1500, 60, "a"));
            Assert.Equal(1920 - 96, EmbeddedNotes.Placement(wide, 1920, 20, 100000, 1000).tickOffset);

            var early = Docs( Note(100, 240, 127, "a"));
            var (tickOffset, trackOffset) = EmbeddedNotes.Placement(early, 1920, 20, 100000, 1000);
            Assert.Equal(0, tickOffset);
            Assert.Equal(0, trackOffset);

            var late = Docs( Note(9000, 240, 0, "a"));
            (tickOffset, trackOffset) = EmbeddedNotes.Placement(late, 1920, 20, 5000, 100);
            Assert.Equal(5000, tickOffset);
            Assert.Equal(100, trackOffset);
        }

        [Fact]
        public void PhonemesGoToTheNoteOfTheWordTheyAreSungIn() {
            var project = Project("Lead");
            var sing = Note(0, 480, 60, "sing");
            var plus = Note(480, 480, 62, "+");
            var a = Note(960, 480, 64, "a");
            var removed = Note(1440, 480, 64, "gone");
            var part = Part(project, 0, 0, 1920, sing, plus, a);
            var phonemes = new[] {
                Phoneme(sing, -60, "s"),
                Phoneme(sing, 0, "ih"),
                Phoneme(sing, 600, "ng"),
                Phoneme(a, 960, "a"),
                // Left from before the note was removed, while phonemes are pending.
                Phoneme(removed, 1440, "g"),
            };

            var doc = Doc(project);
            var voice = EmbeddedNotes.VoiceParts(doc, 0).Single();
            var byNote = EmbeddedNotes.PhonemesByNote(voice, PartNoteLayout.Build(voice, doc.TimeAxis, null), phonemes);
            Assert.Equal(new[] { "s ih", "ng", "a" }, byNote.Select(sung => string.Join(" ", sung.Select(p => p.Phoneme.Phoneme))));
            Assert.Equal(new[] { sing.Id, a.Id }, new[] { byNote[1][0].First.Id, byNote[2][0].First.Id });
        }

        [Fact]
        public void JsonListsEachTracksNotesWithTheirPhonemes() {
            var project = Project("Lead", "Backing");
            var ka = Note(0, 480, 60, "か");
            var plus = Note(480, 480, 62, "+");
            var part = Part(project, 0, 1920, 1920, ka, plus);
            // Notes come by start across parts, even when parts are out of order in the project.
            var earlier = Part(project, 0, 0, 960, Note(0, 480, 55, "la"));
            project.parts.Remove(earlier);
            project.parts.Add(earlier);

            // The user typed "ah" over the phonemizer's "a".
            var bytes = EmbeddedNotes.PhonemesJson(Sung(project,
                (part, new[] { Phoneme(ka, -30, "k"), Phoneme(ka, 0, "a", "ah", index: 1) })));
            // Lyrics stay readable in the UTF-8 rather than escaped.
            Assert.Contains("\"lyric\":\"か\"", Encoding.UTF8.GetString(bytes));
            using var json = JsonDocument.Parse(bytes);
            var rootElement = json.RootElement;
            Assert.False(rootElement.GetProperty("pending").GetBoolean());
            var tracks = rootElement.GetProperty("tracks");
            Assert.Equal(2, tracks.GetArrayLength());
            var lead = tracks[0];
            Assert.Equal(0, lead.GetProperty("index").GetInt32());
            Assert.Equal("Lead", lead.GetProperty("name").GetString());
            Assert.False(lead.GetProperty("pending").GetBoolean());
            var notes = lead.GetProperty("notes");
            Assert.Equal(new[] { 0, 1920, 2400 }, notes.EnumerateArray().Select(n => n.GetProperty("tick").GetInt32()));
            var first = notes[1];
            Assert.Equal(480, first.GetProperty("duration").GetInt32());
            Assert.Equal(60, first.GetProperty("tone").GetInt32());
            Assert.Equal("か", first.GetProperty("lyric").GetString());
            var phonemes = first.GetProperty("phonemes");
            Assert.Equal(2, phonemes.GetArrayLength());
            Assert.Equal("k", phonemes[0].GetProperty("symbol").GetString());
            Assert.Equal(1890, phonemes[0].GetProperty("tick").GetInt32());
            Assert.Equal("ah", phonemes[1].GetProperty("symbol").GetString());
            Assert.Equal("a", phonemes[1].GetProperty("raw").GetString());
            Assert.Equal(0, notes[2].GetProperty("phonemes").GetArrayLength());
            Assert.Equal("Backing", tracks[1].GetProperty("name").GetString());
            Assert.Equal(0, tracks[1].GetProperty("notes").GetArrayLength());
        }

        [Fact]
        public void ATrackIsPendingUntilOpenUtauHasAskedForItsPhonemes() {
            var project = Project("Lead");
            Part(project, 0, 0, 1920, Note(0, 480, 60, "la"));
            using var json = JsonDocument.Parse(EmbeddedNotes.PhonemesJson(Doc(project)));
            Assert.True(json.RootElement.GetProperty("pending").GetBoolean());
        }

        [Fact]
        public void JsonIsPendingWithoutAProject() {
            Assert.Equal("{\"pending\":true,\"tracks\":[]}", Encoding.UTF8.GetString(EmbeddedNotes.PhonemesJson(null)));
        }
    }
}
