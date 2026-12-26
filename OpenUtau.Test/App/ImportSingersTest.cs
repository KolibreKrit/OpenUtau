using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;
using OpenUtau.Api;
using OpenUtau.App.Embedding;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;
using OpenUtau.Plugin.Builtin;
using Xunit;

namespace OpenUtau.Test.App {
    [Collection(RenderSingletonCollection.Name)]
    public class ImportSingersTest {
        class Singer : USinger {
            public Singer() { found = true; loaded = true; }
            public override string Id => "import-choice-test";
            public override string Name => "Chosen singer";
            public override USingerType SingerType => USingerType.Classic;
            public override IList<USubbank> Subbanks { get; } = new List<USubbank>();
            public override string DefaultPhonemizer => typeof(ArpasingPhonemizer).FullName;
        }

        sealed class SingerWithoutPhonemizer : Singer {
            public override string DefaultPhonemizer => "";
        }

        static ClassicSinger Bank(string name, Type? phonemizer = null) {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            VoicebankLoader.IsTest = true;
            var folder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
            var voicebank = new Voicebank { File = Path.Join(folder, "Files", name, "character.txt"), BasePath = folder };
            VoicebankLoader.LoadVoicebank(voicebank);
            voicebank.DefaultPhonemizer = phonemizer == null ? "" : PhonemizerFactory.Get(phonemizer).Id;
            return new ClassicSinger(voicebank);
        }

        static UProject Song(params string[] lyrics) {
            var project = new UProject();
            var part = new UVoicePart { trackNo = 0 };
            var position = 0;
            foreach (var lyric in lyrics) {
                var note = project.CreateNote(64, position, 480);
                note.lyric = lyric;
                part.notes.Add(note);
                position += 480;
            }
            project.parts.Add(part);
            return project;
        }

        // The phonemizer a track starts on when a singer is chosen for it in a language, and what the import reports
        // that singer can't sing.
        static (PhonemizerFactory phonemizer, string[] unsung, ProjectDoc chosen) Choose(ClassicSinger singer, UProject project, string language, string phonemizer = "") {
            SingerManager.Inst.Singers.Add(singer.Id, singer);
            try {
                var chosen = ImportSingers.Select(MutableProjectBridge.FromMutable(project), JsonSerializer.Serialize(new {
                    tracks = new[] { new { svcoverSinger = new { id = singer.Id, phonemizer, language } } }
                }));
                using var report = JsonDocument.Parse(ImportSingers.ReportOf(chosen));
                var track = report.RootElement.GetProperty("tracks")[0];
                var factory = PhonemizerFactory.Get(chosen.Tracks[0].PhonemizerName!)!;
                Assert.Equal(factory.Id, track.GetProperty("phonemizer").GetString());
                Assert.Equal(factory.tag, track.GetProperty("phonemizerName").GetString());
                return (factory, track.GetProperty("unsung").EnumerateArray().Select(word => word.GetString()!).ToArray(), chosen);
            } finally {
                SingerManager.Inst.Singers.Remove(singer.Id);
            }
        }

        [Fact]
        public void AJapaneseSingerChosenForAnEnglishTrackSingsItThroughEnToJa() {
            var (phonemizer, unsung, _) = Choose(Bank("ja_cv"), Song("hello", "world", "think", "love [l ah v]"), "english");
            Assert.Equal(typeof(ENtoJAPhonemizer), phonemizer.type);
            Assert.Empty(unsung);
        }

        // BankOf deletes the folder. The singer's file watcher reloads it for that, or for the files just written, and
        // a reload clears its ID.
        sealed class LoadedOnce : ClassicSinger {
            public LoadedOnce(Voicebank voicebank) : base(voicebank) { }
            public override void Reload() {
                if (!Loaded) base.Reload();
            }
        }

        // A bank of the aliases given and no others.
        static ClassicSinger BankOf(params string[] aliases) {
            var folder = Path.Combine(Path.GetTempPath(), "ImportSingers-" + Guid.NewGuid());
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "character.txt"), "name=Few aliases\n");
            File.WriteAllText(Path.Combine(folder, "character.yaml"), "text_file_encoding: utf-8\n");
            File.WriteAllLines(Path.Combine(folder, "oto.ini"), aliases.Select(alias => $"a.wav={alias},0,0,0,0,0"));
            try {
                var voicebank = new Voicebank { File = Path.Combine(folder, "character.txt"), BasePath = Path.GetTempPath() };
                VoicebankLoader.LoadVoicebank(voicebank);
                var singer = new LoadedOnce(voicebank);
                singer.EnsureLoaded();
                return singer;
            } finally {
                Directory.Delete(folder, true);
            }
        }

        [Fact]
        public void TheReportChecksAWordAfterTheNoteBeforeIt() {
            var enToJa = PhonemizerFactory.Get(typeof(ENtoJAPhonemizer)).Id;
            var aliases = new[] { "- あ", "a あ", "a と", "o う", "u R" };
            Assert.Empty(Choose(BankOf(aliases), Song("ah", "to"), "english", enToJa).unsung);
            Assert.Equal(new[] { "to" }, Choose(BankOf(aliases), Song("to"), "english", enToJa).unsung);
        }

        [Fact]
        public void TheReportChecksAPartsFirstWordWithoutTheNoteInThePartBefore() {
            var enToJa = PhonemizerFactory.Get(typeof(ENtoJAPhonemizer)).Id;
            var project = Song("ah");
            var second = new UVoicePart { trackNo = 0, position = 480 };
            var note = project.CreateNote(64, 0, 480);
            note.lyric = "to";
            second.notes.Add(note);
            project.parts.Add(second);
            var aliases = new[] { "- あ", "a あ", "a と", "o う", "u R" };
            Assert.Equal(new[] { "to" }, Choose(BankOf(aliases), project, "english", enToJa).unsung);
        }

        [Fact]
        public void TheReportLeavesOutAPlusNoteWithNoWordToExtend() {
            var enToJa = PhonemizerFactory.Get(typeof(ENtoJAPhonemizer)).Id;
            var project = Song("hello", "+");
            project.parts.OfType<UVoicePart>().Single().notes.Last().position += 480;
            var (_, unsung, _) = Choose(Bank("ja_cv"), project, "english", enToJa);
            Assert.DoesNotContain("+", unsung);
        }

        [Fact]
        public void TheReportSaysWhenATrackSingsItsClosestSoundsAndLeavesOutWhatIsNoWord() {
            var project = Song("hello", "-", "R", "br", "world");
            var (_, unsung, chosen) = Choose(Bank("ja_cv"), project, "english");
            Assert.Empty(unsung);
            using var report = JsonDocument.Parse(ImportSingers.ReportOf(chosen));
            Assert.True(report.RootElement.GetProperty("tracks")[0].GetProperty("closestSounds").GetBoolean());

            var (_, own, _) = Choose(Bank("ja_cv", typeof(JapanesePresampPhonemizer)), Song("は", "-", "R", "br", "zxqv"), "japanese");
            Assert.Equal(new[] { "zxqv" }, own);
        }

        [Fact]
        public void AnEnglishBankWithoutADefaultSingsAnEnglishTrackThroughItsOwnSymbols() {
            var (phonemizer, unsung, _) = Choose(Bank("en_delta7"), Song("love"), "english");
            Assert.Equal(typeof(EnXSampaPhonemizer), phonemizer.type);
            Assert.Empty(unsung);
        }

        [Fact]
        public void ASingerOfTheTracksLanguageKeepsItsPhonemizer() {
            var (phonemizer, _, _) = Choose(Bank("ja_cv", typeof(ArpasingPhonemizer)), Song("hello"), "english");
            Assert.Equal(typeof(ArpasingPhonemizer), phonemizer.type);
        }

        [Fact]
        public void APhonemizerChosenByHandStaysAndTheReportNamesWhatItCantSing() {
            var factory = PhonemizerFactory.Get(typeof(ArpasingPhonemizer));
            var (phonemizer, unsung, _) = Choose(Bank("ja_cv"), Song("hello", "world", "hello"), "english", factory.Id);
            Assert.Equal(typeof(ArpasingPhonemizer), phonemizer.type);
            Assert.Equal(new[] { "hello", "world" }, unsung);
        }

        [Fact]
        public void ASingerNoPhonemizerFitsKeepsItsOwnAndTheReportNamesItsWords() {
            var (phonemizer, unsung, _) = Choose(Bank("zh_cvvc", typeof(ChineseCVVCPhonemizer)), Song("hello", "world"), "english");
            Assert.Equal(typeof(ChineseCVVCPhonemizer), phonemizer.type);
            Assert.Equal(new[] { "hello", "world" }, unsung);
        }

        [Fact]
        public void AJapaneseTrackOnAJapaneseBankWithoutADefaultKeepsWhatSingsIt() {
            var (phonemizer, unsung, _) = Choose(Bank("ja_cv"), Song("は", "か"), "japanese");
            Assert.Equal(typeof(DefaultPhonemizer), phonemizer.type);
            Assert.Empty(unsung);
        }

        [Fact]
        public void AChosenSingerWithoutAPhonemizerDoesNotInheritAnotherSingers() {
            var singer = new SingerWithoutPhonemizer();
            SingerManager.Inst.Singers.Add(singer.Id, singer);
            try {
                var project = new UProject();
                project.tracks[0].phonemizer = PhonemizerFactory.Get(typeof(ArpasingPhonemizer)).Id;
                var chosen = ImportSingers.Select(MutableProjectBridge.FromMutable(project), JsonSerializer.Serialize(new {
                    tracks = new[] { new { svcoverSinger = new { id = singer.Id, phonemizer = "" } } }
                }));
                Assert.Equal(typeof(DefaultPhonemizer).FullName, chosen.Tracks[0].PhonemizerName);
            } finally {
                SingerManager.Inst.Singers.Remove(singer.Id);
            }
        }

        [Fact]
        public void AChoiceSetsOnlyItsTrackAndKeepsTheDefaultOnOtherTracks() {
            var singer = new Singer();
            var factory = PhonemizerFactory.Get(typeof(JapaneseVCVPhonemizer));
            SingerManager.Inst.Singers.Add(singer.Id, singer);
            try {
                var project = new UProject();
                project.tracks.Add(new UTrack(project));
                using var catalog = JsonDocument.Parse(ImportSingers.Catalog());
                Assert.Equal("svcover.openutau-import-singers/1", catalog.RootElement.GetProperty("schema").GetString());
                Assert.Contains(catalog.RootElement.GetProperty("singers").EnumerateArray(),
                    entry => entry.GetProperty("id").GetString() == singer.Id
                        && entry.GetProperty("name").GetString() == singer.Name);
                var original = MutableProjectBridge.FromMutable(project);
                var chosen = ImportSingers.Select(original, JsonSerializer.Serialize(new {
                    tracks = new object[] { new { }, new {
                        svcoverSinger = new { id = singer.Id, phonemizer = factory.Id }
                    } }
                }));
                Assert.Same(original.Tracks[0], chosen.Tracks[0]);
                Assert.Equal((singer.Id, factory.Id), (chosen.Tracks[1].SingerId, chosen.Tracks[1].PhonemizerName));
                var folder = Path.Combine(Path.GetTempPath(), "ImportSinger-" + Guid.NewGuid());
                Directory.CreateDirectory(folder);
                try {
                    var svp = JsonNode.Parse(EmbeddedImportTest.Svp)!;
                    svp["tracks"]![1]!["svcoverSinger"] = JsonSerializer.SerializeToNode(new { id = singer.Id, phonemizer = factory.Id });
                    var source = Path.Combine(folder, "song.svp");
                    File.WriteAllText(source, svp.ToJsonString());
                    var destination = Path.Combine(folder, "song.ustx");
                    var importedNames = EmbeddedHost.Import(source, destination);
                    using var report = JsonDocument.Parse(importedNames);
                    Assert.Equal("svcover.openutau-imported-singers/1", report.RootElement.GetProperty("schema").GetString());
                    Assert.Equal(JsonValueKind.Null, report.RootElement.GetProperty("tracks")[0].GetProperty("singer").ValueKind);
                    Assert.Equal("Chosen singer", report.RootElement.GetProperty("tracks")[1].GetProperty("singer").GetString());
                    var imported = global::OpenUtau.Core.Format.Ustx.Load(destination);
                    Assert.Equal(singer.Id, imported.tracks[1].singer);
                    Assert.Equal(factory.Id, imported.tracks[1].phonemizer);
                    svp["tracks"]![1]!["svcoverSinger"]!["id"] = "not-installed";
                    File.WriteAllText(source, svp.ToJsonString());
                    var rejected = Path.Combine(folder, "rejected.ustx");
                    Assert.Throws<InvalidOperationException>(() => EmbeddedHost.Import(source, rejected));
                    Assert.False(File.Exists(rejected));
                } finally { Directory.Delete(folder, true); }
            } finally {
                SingerManager.Inst.Singers.Remove(singer.Id);
            }
        }
    }
}
