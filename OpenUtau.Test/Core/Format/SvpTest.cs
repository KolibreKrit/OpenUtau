using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Xunit;

using OpenUtau.Api;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Plugin.Builtin;

namespace OpenUtau.Core.Format {
    [Collection(RenderSingletonCollection.Name)]
    public class SvpTest : IDisposable {
        readonly string basePath;
        readonly string folder = Path.Combine(Path.GetTempPath(), "SvpTest-" + Guid.NewGuid());
        readonly List<string> installed = new List<string>();
        readonly List<string> recentSingers = Preferences.Default.RecentSingers.ToList();
        readonly Dictionary<string, string> singerPhonemizers = new Dictionary<string, string>(Preferences.Default.SingerPhonemizers);

        public SvpTest() {
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            basePath = Path.Join(dir, "Files", "Svp");
            Directory.CreateDirectory(folder);
            // As OpenUtau does when it starts: voicebanks' text is in Shift JIS, and it finds these phonemizers in its
            // plugins.
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            PhonemizerFactory.Get(typeof(ArpasingPhonemizer));
            PhonemizerFactory.Get(typeof(JapaneseVCVPhonemizer));
        }

        public void Dispose() {
            Directory.Delete(folder, true);
            foreach (var singer in installed) {
                Directory.Delete(singer, true);
            }
            if (installed.Count > 0) {
                SingerManager.Inst.SearchAllSingers();
            }
            Preferences.Default.RecentSingers = recentSingers;
            Preferences.Default.SingerPhonemizers = singerPhonemizers;
        }

        // Installs a voicebank whose own phonemizer is the given one, or none, and returns its id.
        string Install(string name, Type? phonemizer) {
            var singer = Path.Combine(PathManager.Inst.SingersPath, name);
            Directory.CreateDirectory(singer);
            installed.Add(singer);
            File.WriteAllText(Path.Combine(singer, "character.txt"), $"name={name}\n");
            if (phonemizer != null) {
                File.WriteAllText(Path.Combine(singer, "character.yaml"), $"default_phonemizer: {phonemizer.FullName}\n");
            }
            SingerManager.Inst.SearchAllSingers();
            return SingerManager.Inst.Singers.Values.Single(s => s.Name == name).Id;
        }

        // A SynthV project with a note on each track, whose voice sings a language, or the one chosen for it.
        string WriteSvp(params (string name, string language, string languageOverride)[] tracks) {
            var path = Path.Combine(folder, "song.svp");
            File.WriteAllText(path, JsonSerializer.Serialize(new {
                version = 153,
                time = new {
                    meter = new[] { new { index = 0, numerator = 4, denominator = 4 } },
                    tempo = new[] { new { position = 0, bpm = 120.0 } },
                },
                library = Array.Empty<object>(),
                tracks = tracks.Select(track => new {
                    track.name,
                    mainGroup = new {
                        uuid = track.name, name = "main",
                        notes = new[] { new { onset = 0, duration = 705600000, lyrics = "la", pitch = 60 } },
                    },
                    mainRef = new {
                        groupID = track.name, blickOffset = 0,
                        database = new { name = "SynthV voice", track.language, track.languageOverride },
                    },
                }),
            }));
            return path;
        }

        // The SVP's track of that name. It isn't always first, since a new project starts with an empty track.
        static UTrack Track(UProject project, string name) =>
            project.tracks.Single(track => track.TrackName == name);

        // A track that names no phonemizer opens with the default one.
        static (string?, string, string?) Setup(UTrack track) =>
            (track.Singer?.Found == true ? track.Singer.Id : null, track.phonemizer ?? typeof(DefaultPhonemizer).FullName!, track.RendererSettings.renderer);

        UWavePart LoadWavePart(string file) {
            var project = SVP.Load(Path.Join(basePath, file));
            return Assert.Single(project.parts.OfType<UWavePart>());
        }

        [Fact]
        public void AudioTrackLoads() {
            var part = LoadWavePart("instrumental.svp");

            Assert.True(File.Exists(part.FilePath));
            // Measured from the file.
            Assert.Equal(Wave.GetDurationMs(part.FilePath), part.fileDurationMs);
        }

        [Fact]
        public void TracksAreTheSvpsOwn() {
            // No empty track from the new project comes before them.
            var project = SVP.Load(Path.Join(basePath, "instrumental.svp"));

            Assert.Equal(new[] { "Audio" }, project.tracks.Select(track => track.TrackName));
            Assert.Equal(0, Assert.Single(project.parts).trackNo);
        }

        [Fact]
        public void MissingAudioKeepsDeclaredDuration() {
            // The SVP declares the audio length, so a track whose file is absent keeps
            // its place and its length instead of being dropped on import.
            var part = LoadWavePart("missing-audio.svp");

            Assert.False(File.Exists(part.FilePath));
            Assert.Equal(50, part.fileDurationMs, 3);
        }

        [Fact]
        public void ExportRoundTripsNotesAndTiming() {
            var project = new UProject();
            Ustx.AddDefaultExpressions(project);
            project.timeSignatures = new() { new UTimeSignature(0, 4, 4) };
            project.tempos = new() { new UTempo(0, 120.0) };
            project.tracks.Clear();
            var track = new UTrack(project) { TrackNo = 0, TrackName = "Vocal", Singer = USinger.CreateMissing("Test") };
            project.tracks.Add(track);
            var part = new UVoicePart { trackNo = 0, position = 240, name = "Part" };
            part.Duration = 960;
            var note = project.CreateNote(60, 0, 480);
            note.lyric = "a [ka]";
            note.vibrato = new UVibrato {
                depth = 10,
                length = 50,
                period = 100,
            };
            part.notes.Add(note);
            // A curve exercises the same part relative offset as the notes.
            var pitchCurve = new UCurve(project.expressions[Ustx.PITD]);
            for (int i = 0; i <= 480; i += 5) {
                pitchCurve.xs.Add(i);
                pitchCurve.ys.Add(i == 240 ? 100 : 0);
            }
            part.curves.Add(pitchCurve);
            project.parts.Add(part);
            Assert.Single(project.tracks);

            // 120 BPM, 480 ticks per beat: one beat is 0.5 s.
            const double blicksPerTick = 705600000.0 / 480.0;
            string path = Path.Combine(basePath, "_debug_roundtrip.svp");
            try {
                SVP.Save(path, project);
                Assert.Equal(ProjectFormats.Svp, Formats.DetectProjectFormat(path));

                var raw = File.ReadAllText(path);
                var root = System.Text.Json.Nodes.JsonNode.Parse(raw);
                Assert.Equal(1, root["tracks"].AsArray().Count);

                // onsets and curve points are relative to blickOffset (= part.position),
                // so neither may carry the part offset a second time.
                var mainRef = root["tracks"][0]["mainRef"];
                Assert.Equal((long)Math.Round(240 * blicksPerTick), mainRef["blickOffset"].GetValue<long>());
                var mainGroup = root["tracks"][0]["mainGroup"];
                var rawNote = mainGroup["notes"][0];
                Assert.Equal(0, rawNote["onset"].GetValue<long>());
                Assert.Equal((long)Math.Round(480 * blicksPerTick), rawNote["duration"].GetValue<long>());
                // tF0VbrStart is in seconds, not milliseconds.
                Assert.Equal(0.25, rawNote["systemAttributes"]["tF0VbrStart"].GetValue<double>(), 2);
                var points = mainGroup["parameters"]["pitchDelta"]["points"].AsArray();
                Assert.Equal(0, points[0].GetValue<long>());
                Assert.Equal((long)Math.Round(480 * blicksPerTick), points[points.Count - 2].GetValue<long>());

                var loaded = SVP.Load(path);
                var loadedTrack = Assert.Single(loaded.tracks);
                Assert.Equal("Vocal", loadedTrack.TrackName);
                var loadedPart = Assert.Single(loaded.parts.OfType<UVoicePart>());
                Assert.Equal(240, loadedPart.position);
                var loadedNote = Assert.Single(loadedPart.notes);
                Assert.Equal(0, loadedNote.position);
                Assert.Equal(60, loadedNote.tone);
                Assert.Equal(480, loadedNote.duration);
                Assert.Equal("a [ka]", loadedNote.lyric);
                Assert.Equal(50, loadedNote.vibrato.length, 1);
                Assert.Equal(120.0, Assert.Single(loaded.tempos).bpm, 3);
            } finally {
                if (File.Exists(path)) {
                    File.Delete(path);
                }
            }
        }
        [Fact]
        public void Sv1ExportWritesSv1DialectAndRoundTrips() {
            var project = new UProject();
            Ustx.AddDefaultExpressions(project);
            project.timeSignatures = new() { new UTimeSignature(0, 4, 4) };
            project.tempos = new() { new UTempo(0, 120.0) };
            project.tracks.Clear();
            var track = new UTrack(project) { TrackNo = 0, TrackName = "Vocal", Singer = USinger.CreateMissing("Test") };
            project.tracks.Add(track);
            var part = new UVoicePart { trackNo = 0, position = 0, name = "Part" };
            part.Duration = 960;
            var note = project.CreateNote(60, 0, 480);
            note.lyric = "a [ka]";
            part.notes.Add(note);
            project.parts.Add(part);

            string path = Path.Combine(basePath, "_debug_sv1.svp");
            try {
                SVP.SaveSv1(path, project);

                // An SV1 project has to be detected as Svp (not Sv2), otherwise the
                // importer takes the isSv2:false branch.
                Assert.Equal(ProjectFormats.Svp, Formats.DetectProjectFormat(path));

                var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path));
                Assert.Equal(113, root["version"].GetValue<int>());
                // None of the SV2 only fields may appear.
                var raw = File.ReadAllText(path);
                foreach (var key in new[] { "mouthOpening", "pitchControls", "musicalType", "pitchTakes", "timbreTakes", "vocalModes", "blickAbsoluteBegin" }) {
                    Assert.DoesNotContain($"\"{key}\"", raw);
                }
                var group = root["tracks"][0]["mainGroup"];
                Assert.True(group["parameters"]["pitchDelta"] != null);
                Assert.True(group["parameters"]["toneShift"] != null);
                Assert.Single(group["notes"].AsArray());

                var loaded = SVP.Load(path);
                var loadedPart = Assert.Single(loaded.parts.OfType<UVoicePart>());
                var loadedNote = Assert.Single(loadedPart.notes);
                Assert.Equal(60, loadedNote.tone);
                Assert.Equal(480, loadedNote.duration);
                Assert.Equal("a [ka]", loadedNote.lyric);
            } finally {
                if (File.Exists(path)) {
                    File.Delete(path);
                }
            }
        }

        [Fact]
        public void EachTrackStartsWithAnInstalledSingerOfItsVoicesLanguage() {
            // OpenUtau would otherwise render nothing until someone chose each track's singer.
            var english = Install("English singer", typeof(ArpasingPhonemizer));
            var japanese = Install("Japanese singer", typeof(JapaneseVCVPhonemizer));

            var project = SVP.Load(WriteSvp(("Lead", "english", ""), ("Harmony", "english", "japanese")));

            var renderer = Renderers.GetDefaultRenderer(USingerType.Classic);
            Assert.Equal((english, typeof(ArpasingPhonemizer).FullName, renderer), Setup(Track(project, "Lead")));
            Assert.Equal((japanese, typeof(JapaneseVCVPhonemizer).FullName, renderer), Setup(Track(project, "Harmony")));
        }

        [Fact]
        public void ATrackStartsWithTheSingerOfItsLanguageChosenLast() {
            var alto = Install("Alto", typeof(ArpasingPhonemizer));
            var bass = Install("Bass", typeof(ArpasingPhonemizer));
            var japanese = Install("Japanese singer", typeof(JapaneseVCVPhonemizer));
            var svp = WriteSvp(("Lead", "english", ""));
            Assert.Equal(alto, Track(SVP.Load(svp), "Lead").Singer.Id);

            Preferences.Default.RecentSingers = new List<string> { japanese, bass };

            Assert.Equal(bass, Track(SVP.Load(svp), "Lead").Singer.Id);
        }

        [Fact]
        public void ASingerSingsTheLanguageOfThePhonemizerChosenForIt() {
            // Until then it sings its own phonemizer's English, and no installed singer sings the track's Japanese.
            var singer = Install("Singer", typeof(ArpasingPhonemizer));
            var svp = WriteSvp(("Lead", "japanese", ""));
            Assert.Equal((null, typeof(DefaultPhonemizer).FullName, null), Setup(Track(SVP.Load(svp), "Lead")));

            Preferences.Default.SingerPhonemizers[singer] = typeof(JapaneseVCVPhonemizer).FullName!;

            var renderer = Renderers.GetDefaultRenderer(USingerType.Classic);
            Assert.Equal((singer, typeof(JapaneseVCVPhonemizer).FullName, renderer),
                Setup(Track(SVP.Load(svp), "Lead")));
        }
    }
}
