using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Embedding;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.X11;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Audio;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.DawIntegration;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using Serilog;

namespace OpenUtau.App.Embedding {
    /// <summary>
    /// Lets a native macOS, Linux or Windows application show OpenUtau's piano roll inside its own window.
    /// The application starts the .NET runtime with OpenUtau.dll as the app, then calls these
    /// entry points on its main thread. OpenUtau opens no windows of its own, except dialogs.
    /// </summary>
    public static class EmbeddedHost {
        static EmbeddableControlRoot? root;
        // On Linux, the XEmbed client window that shows root.
        static XEmbedPlug? plug;
        static PianoRoll? pianoRoll;
        // The piano roll with the track bar above it.
        static DockPanel? editor;
        static TrackBar? trackBar;
        static Window? dialogOwner;
        static bool ready;
        internal static bool Ready => ready;
        // The latest OpenProject still reading its file, which a later open or a close replaces.
        static object? opening;
        public static bool Opening => opening != null;
        // Ready, with no project still being read, so the open project is the one the application last opened.
        internal static bool Usable => ready && !Opening;
        // The file the last open couldn't read, until the next open or close.
        public static string? Unopened { get; private set; }
        // The open that waits for OpenUtau to be ready: the project's file, and the copy to read in its place.
        static (string file, string? copy)? pendingProject;
        // The last call to show a track or notes before OpenUtau was usable, run once it is.
        static Action? pendingView;
        // A scroll waiting for the piano roll to have a size, replaced by the next.
        static IDisposable? pendingScroll;
        static string? pendingServer;
        // Start's search for tools, singers and plugins.
        static Task loading = Task.CompletedTask;
        static string importedSingers = "{}";
        // Made when first shown, so an import before Start, as in tests, doesn't tie Avalonia to its thread.
        static TextBlock? statusText;
        static TextBlock status => statusText ??= new() {
            Text = "Starting OpenUtau…",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void TransportFunction(int command, double ms);
        static TransportFunction? transport;
        const int playOrPause = 0, pause = 1, seek = 2;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void TextFunction(IntPtr context, IntPtr utf8, int length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void ListenerFunction(int change);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void MixFunction(IntPtr utf8, int length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void SamplesFunction(IntPtr context, IntPtr samples, int frames);
        static Action<int>? listener;
        static TellChanges? tellChanges;
        // One bit for each change waiting to be told, so changes in quick succession are told once.
        static int untold;
        const int phonemesChanged = 0, projectEdited = 1;

        /// <summary>OpenUtau renders the project ahead of playback when it loads and after each edit. A part
        /// whose phonemes arrive after that render has started is left out of it, and OpenUtau's own playback
        /// would render it on demand. The application plays the song instead, so OpenUtau renders again once
        /// the phonemes arrive.</summary>
        sealed class RenderWhenPhonemized : ICmdSubscriber {
            public void OnNext(UCommand cmd, bool isUndo) {
                if (cmd is PhonemizedNotification phonemized) {
                    DocManager.Inst.ExecuteCmd(new PreRenderNotification(phonemized.part));
                }
            }
        }

        /// <summary>Offers to remap a track's voice colors when OpenUtau asks, as the standalone OpenUtau's main window
        /// does: after a project opens, and after a track's singer changes in the track bar. Without it, a DiffSinger
        /// track that changes to a singer with other subbanks keeps its old color numbers, and sings in other colors.
        /// The dialogs open over the piano roll, owned by <see cref="DialogOwner"/>, which keeps them over it but blocks
        /// nothing else, so the application can replace the project while one is open. That closes them, unapplied.</summary>
        public sealed class RemapVoiceColors : ICmdSubscriber {
            readonly VoiceColorRemapper remapper = new VoiceColorRemapper(DialogOwner);

            public void OnNext(UCommand cmd, bool isUndo) {
                if (cmd is LoadProjectNotification) {
                    remapper.DismissPending();
                } else if (cmd is VoiceColorRemappingNotification remap) {
                    remapper.Handle(remap);
                }
            }
        }

        /// <summary>Tells the application when what <see cref="ReadPhonemes"/> reports may have changed. Edits
        /// that change what OpenUtau sings, such as tempo or expressions, phonemize again, so they are told when
        /// the phonemes arrive. Vibrato changes nothing reported.</summary>
        sealed class TellChanges : ICmdSubscriber {
            public void OnNext(UCommand cmd, bool isUndo) {
                if (cmd is PhonemizedNotification || cmd is LoadProjectNotification
                    || cmd is TrackCommand || cmd is PartCommand
                    || cmd is NoteCommand && cmd is not VibratoCommand) {
                    Tell(phonemesChanged);
                }
                if (cmd is not UNotification) {
                    Tell(projectEdited);
                }
            }
        }

        static void Tell(int change) {
            if (listener == null) {
                return;
            }
            // Only a change with nothing else waiting posts, and the post tells all that wait by then.
            if (Interlocked.Or(ref untold, 1 << change) != 0) {
                return;
            }
            Dispatcher.UIThread.Post(() => {
                int changes = Interlocked.Exchange(ref untold, 0);
                for (int i = 0; i < 31; ++i) {
                    if ((changes & (1 << i)) != 0) {
                        listener?.Invoke(i);
                    }
                }
            });
        }

        static string? Utf8(IntPtr text) => text == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(text);

        static int Guard(string what, Action action) {
            try {
                action();
                return 0;
            } catch (Exception e) {
                if (showcase != null) {
                    try { RestoreShowcase(); }
                    catch (Exception restore) { Log.Error(restore, "Embedded OpenUtau: Stage restoration failed"); }
                }
                Log.Error(e, $"Embedded OpenUtau: {what} failed");
                Console.Error.WriteLine($"Embedded OpenUtau: {what} failed: {e}");
                return 1;
            }
        }

        // The application says which track needs a singer, so its notes need no sound in the mix.
        public static void KeepSingerlessTracksSilent() => SineRenderer.Disabled = true;

        /// <summary>Starts Avalonia and OpenUtau without any OpenUtau window. A null data path
        /// uses OpenUtau's usual data folder. On Linux, Avalonia runs on X11, and its events wait for
        /// <see cref="Pump"/>.</summary>
        [UnmanagedCallersOnly]
        public static int Start(IntPtr dataPath, IntPtr cachePath) => Guard("start", () => {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            PathManager.DataPathOverride = Utf8(dataPath);
            PathManager.CachePathOverride = Utf8(cachePath);
            // OpenUtau runs in the application's process, so a GPU runner's native abort would end the application, and
            // the WebGPU plugin's can't be caught. The runner chosen in the preferences, which the standalone OpenUtau
            // may share, is left as it is. Set before anything reads the preferences, which would register the plugin.
            Onnx.RunnerOverride = "CPU";
            KeepSingerlessTracksSilent();
            Program.InitLogging();
            Log.Information($"Embedded OpenUtau. Data path = {PathManager.Inst.DataPath}");
            App.Embedded = true;
            var builder = Program.BuildAvaloniaApp();
            if (OperatingSystem.IsLinux()) {
                // XEmbed, which puts the piano roll in the application's window, is X11's. Wayland has none.
                builder.UseX11();
            }
            builder
                .With(new MacOSPlatformOptions {
                    DisableAvaloniaAppDelegate = true,
                    DisableNativeMenus = true,
                    DisableDefaultApplicationMenuItems = true,
                    DisableSetProcessName = true,
                })
                .SetupWithLifetime(new ClassicDesktopStyleApplicationLifetime {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown,
                });
            AvaloniaSynchronizationContext.InstallIfNeeded();
            var mainThread = Thread.CurrentThread;
            var mainScheduler = TaskScheduler.FromCurrentSynchronizationContext();
            loading = Task.Run(() => {
                ToolsManager.Inst.Initialize();
                SingerManager.Inst.Initialize();
                DocManager.Inst.Initialize(mainThread, mainScheduler);
                DocManager.Inst.PostOnUIThread = action => Dispatcher.UIThread.Post(action);
                // The hosting application plays the sound.
                PlaybackManager.Inst.AudioOutput = new DummyAudioOutput();
            });
            loading.ContinueWith(t => {
                var failure = t.Exception?.InnerException;
                PianoRollViewModel? viewModel = null;
                if (failure == null) {
                    try {
                        // An Avalonia object belongs to the thread that makes it, and the view model makes some, such
                        // as ThemeManager's brushes when it first uses ThemeManager, so it is made on the main thread.
                        viewModel = new PianoRollViewModel();
                    } catch (Exception e) {
                        failure = e;
                    }
                }
                if (viewModel == null) {
                    Log.Error(failure, "Embedded OpenUtau failed to start.");
                    status.Text = $"OpenUtau couldn't start. {failure?.Message}";
                    return;
                }
                pianoRoll = new PianoRoll(viewModel);
                pianoRoll.InitializePianoRollWindowAsync();
                pianoRoll.ViewModel.PlaybackViewModel = new PlaybackViewModel();
                DocManager.Inst.AddSubscriber(new RenderWhenPhonemized());
                DocManager.Inst.AddSubscriber(new RemapVoiceColors());
                var bar = trackBar = new TrackBar(ShowTrack);
                DockPanel.SetDock(bar, Dock.Top);
                editor = new DockPanel { Children = { bar, pianoRoll } };
                BindEmptyEditorUndo(editor, pianoRoll);
                // A menu or tooltip that is a window of its own opens away from what opened it, as far right and down
                // as the piano roll is from the corner of the application's window. A tooltip takes the setting from
                // the control that has it, not from its popup.
                editor.Styles.Add(new Style(x => x.OfType<Popup>()) {
                    Setters = { new Setter(Popup.ShouldUseOverlayLayerProperty, true) },
                });
                editor.Styles.Add(new Style(x => x.Is<Control>()) {
                    Setters = { new Setter(ToolTip.ShouldUseOverlayLayerProperty, true) },
                });
                ready = true;
                Log.Information("Embedded OpenUtau ready.");
                EmbeddedMix.Schedule();
                bool shown = root != null;
                // The piano roll's first layout takes a second or more, so it happens now, while the application
                // restores the rest of a session, rather than when the application first shows the piano roll.
                var top = Root();
                top.Content = editor;
                top.Prepare();
                if (shown) {
                    pianoRoll.Focus();
                }
                if (pendingProject is var (file, copy)) {
                    Open(file, copy);
                }
                if (!Opening) {
                    RunPendingView();
                }
                if (pendingServer != null) {
                    ConnectTo(pendingServer);
                }
            }, CancellationToken.None, TaskContinuationOptions.None, mainScheduler);
        });

        /// <summary>Returns the view showing the piano roll, the same view each time, for the application to add to
        /// its own window. On macOS it is a retained NSView for the application's view hierarchy. On Linux it is the
        /// X11 window of an XEmbed client, for an XEmbed embedder in the application's window to take. On Windows it is
        /// a child HWND, for the application to give a parent.</summary>
        [UnmanagedCallersOnly]
        public static IntPtr CreateView() {
            IntPtr view = IntPtr.Zero;
            Guard("create view", () => {
                var top = Root();
                top.Content = ready ? editor : status;
                top.Prepare();
                top.StartRendering();
                if (ready) {
                    pianoRoll?.Focus();
                }
                view = plug != null ? plug.Handle
                    : OperatingSystem.IsWindows() ? top.TryGetPlatformHandle()!.Handle
                    : ((IMacOSTopLevelPlatformHandle)top.TryGetPlatformHandle()!).GetNSViewRetained();
            });
            return view;
        }

        static EmbeddableControlRoot Root() {
            if (root == null) {
                var created = CreateRoot();
                // As the detached piano roll window does, give the piano roll the keyboard.
                created.GotFocus += (_, e) => {
                    if (e.Source == created && ready) {
                        pianoRoll?.Focus();
                    }
                };
                root = created;
            }
            return root;
        }

        static EmbeddableControlRoot CreateRoot() {
            if (!OperatingSystem.IsLinux()) {
                var embedded = new EmbeddableControlRoot();
                if (OperatingSystem.IsWindows()) {
                    if (embedded.TryGetPlatformHandle()?.Handle is null or 0) {
                        throw new InvalidOperationException("No window for the embedded top level");
                    }
                    // Avalonia clears its focus when the window loses Windows's, and restores it only as a top-level
                    // window activates, which a child window never does. It runs before the key or click that follows.
                    Win32Properties.AddWndProcHookCallback(embedded, (IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled) => {
                        const uint gotFocus = 0x0007;
                        if (message == gotFocus && ready && embedded.FocusManager?.GetFocusedElement() == null) {
                            pianoRoll?.Focus();
                        }
                        return IntPtr.Zero;
                    });
                } else if (embedded.TryGetPlatformHandle() is not IMacOSTopLevelPlatformHandle) {
                    throw new InvalidOperationException("No NSView for the embedded top level");
                }
                return embedded;
            }
            plug = XEmbedPlug.Create();
            // The plug keeps its top level to itself, and content set on it joins that top level straight away.
            plug.Content = status;
            return TopLevel.GetTopLevel(status) as EmbeddableControlRoot
                ?? throw new InvalidOperationException("No top level for the XEmbed client");
        }

        /// <summary>Runs what OpenUtau has waiting on Linux, where OpenUtau's X11 events and jobs wait for the
        /// application's run loop: the X11 events that have arrived, then the jobs and timers due. The application
        /// calls it on the main thread every few milliseconds, as from a timer. It returns once nothing above
        /// background work waits, or after 50 ms while X11 input keeps arriving. Jobs still run while no input waits,
        /// so a stream of them holds the application's main thread until it ends, as it would hold OpenUtau's own
        /// loop. On macOS and Windows the application's run loop runs OpenUtau's, so the application never needs to call
        /// it.</summary>
        [UnmanagedCallersOnly]
        public static int Pump() => Guard("pump", RunPending);

        /// <summary>The managed part of <see cref="Pump"/>.</summary>
        public static void RunPending() {
            var frame = new DispatcherFrame();
            // Background jobs wait for the X11 events that have arrived, so this runs once those and the jobs above
            // it have.
            Dispatcher.UIThread.Post(() => frame.Continue = false, DispatcherPriority.Background);
            using var deadline = DispatcherTimer.RunOnce(() => frame.Continue = false,
                TimeSpan.FromMilliseconds(50), DispatcherPriority.Send);
            Dispatcher.UIThread.PushFrame(frame);
        }

        /// <summary>Opens a USTX project in place of the current one. It reads the file on another thread, so this
        /// returns first, and until the project opens, snapshots wait, calls to show a track or notes wait as they do
        /// before OpenUtau is ready, and the project has no changes to save or phonemes to read. If the file can't be
        /// read, an empty project opens and the snapshots name the file as <c>unopened</c>.</summary>
        [UnmanagedCallersOnly]
        public static int OpenProject(IntPtr path) => Guard("open project", () =>
            OpenWhenReady(Utf8(path) ?? throw new ArgumentNullException(nameof(path)), null));

        /// <summary>Opens the USTX <see cref="WriteProjectCopy"/> wrote at <paramref name="copy"/> as the project at
        /// <paramref name="path"/>, as <see cref="OpenProject"/> opens that, with the copy's changes unsaved. The
        /// project's file stays as it is until a save writes them there. If the copy can't be read, an empty project
        /// opens and the snapshots name the copy as <c>unopened</c>.</summary>
        [UnmanagedCallersOnly]
        public static int OpenProjectCopy(IntPtr copy, IntPtr path) => Guard("open project copy", () =>
            OpenWhenReady(Utf8(path) ?? throw new ArgumentNullException(nameof(path)),
                Utf8(copy) ?? throw new ArgumentNullException(nameof(copy))));

        static void OpenWhenReady(string file, string? copy) {
            if (ready) {
                Open(file, copy);
            } else {
                pendingProject = (file, copy);
            }
        }

        /// <summary>Writes the open project, with its unsaved changes, to <paramref name="destination"/> for
        /// <see cref="OpenProjectCopy"/>, without saving it: the project keeps its file, and its changes stay unsaved.
        /// The copy appears whole or not at all, replacing any file there.</summary>
        [UnmanagedCallersOnly]
        public static int WriteProjectCopy(IntPtr destination) => Guard("write project copy", () => {
            if (!Usable) {
                throw new InvalidOperationException("No project is open to copy");
            }
            WriteCopy(Utf8(destination) ?? throw new ArgumentNullException(nameof(destination)));
        });

        /// <summary>The managed part of <see cref="WriteProjectCopy"/>. Wave parts are written relative to the
        /// project's own file, which <see cref="OpenProjectCopy"/> reads them from.</summary>
        public static void WriteCopy(string destination) => WriteFor(DocManager.Inst.Project.FilePath, destination);

        /// <summary>Writes the open project, with its unsaved changes, to <paramref name="path"/> as a save there would,
        /// for <see cref="MoveProject"/>. Until that the project keeps its file, and its changes stay unsaved. The file
        /// appears whole or not at all, replacing any there. It fails if the project has no file, as the empty one in
        /// place of an <see cref="Unopened"/> project doesn't.</summary>
        [UnmanagedCallersOnly]
        public static int WriteProjectAs(IntPtr path) => Guard("write project as", () => {
            if (!Usable) {
                throw new InvalidOperationException("No project is open to write");
            }
            WriteAs(Utf8(path) ?? throw new ArgumentNullException(nameof(path)));
        });

        /// <summary>The managed part of <see cref="WriteProjectAs"/>.</summary>
        public static void WriteAs(string path) {
            if (!HasFile) {
                throw new InvalidOperationException("The open project has no file");
            }
            WriteFor(path, path);
        }

        /// <summary>Makes the file <see cref="WriteProjectAs"/> wrote the open project's own, as Save As would, keeping
        /// its Undo. It writes nothing, and the project's last file stays as it is. Call it before anything else changes
        /// the project.</summary>
        [UnmanagedCallersOnly]
        public static int MoveProject(IntPtr path) => Guard("move project", () => {
            if (!Usable) {
                throw new InvalidOperationException("No project is open to move");
            }
            Move(Utf8(path) ?? throw new ArgumentNullException(nameof(path)));
        });

        /// <summary>The managed part of <see cref="MoveProject"/>.</summary>
        public static void Move(string path) {
            if (!HasFile) {
                throw new InvalidOperationException("The open project has no file");
            }
            if (!File.Exists(path)) {
                throw new FileNotFoundException("The project wasn't written there", path);
            }
            DocManager.Inst.ExecuteCmd(new SaveProjectNotification(path) { Written = true });
        }

        /// <summary>Writes the open project to <paramref name="destination"/> with its wave parts relative to
        /// <paramref name="home"/>.</summary>
        static void WriteFor(string home, string destination) {
            var project = DocManager.Inst.Project;
            var version = project.ustxVersion;
            var file = project.FilePath;
            // The project in memory has the current format, whatever version it was read from.
            project.ustxVersion = Core.Format.Ustx.kUstxVersion;
            project.FilePath = home;
            try {
                project.BeforeSave();
                WholeFile.Write(destination, Yaml.DefaultSerializer.Serialize(project), ".copying", replace: true);
            } finally {
                project.ustxVersion = version;
                project.FilePath = file;
                project.AfterSave();
            }
            Log.Information($"Embedded OpenUtau wrote a copy of its project to {destination}");
        }

        /// <summary>Puts an empty project in place of the current one, discarding unsaved changes, so
        /// nothing of the last project shows or plays.</summary>
        [UnmanagedCallersOnly]
        public static int CloseProject() => Guard("close project", () => {
            RestoreShowcase();
            pendingProject = null;
            pendingView = null;
            opening = null;
            Unopened = null;
            if (ready) {
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                DocManager.Inst.Recovered = false;
                Log.Information("Embedded OpenUtau closed its project");
            }
        });

        /// <summary>Reads a project in another format, such as an SVP, through OpenUtau's own importer, and saves it
        /// as a new USTX without opening it, so the open project stays as it was.</summary>
        [UnmanagedCallersOnly]
        public static int ImportProject(IntPtr source, IntPtr destination) => Guard("import project", () => {
            importedSingers = Import(Utf8(source) ?? throw new ArgumentNullException(nameof(source)),
                Utf8(destination) ?? throw new ArgumentNullException(nameof(destination)));
        });

        static void SendText(IntPtr callback, IntPtr context, string json) {
            if (callback == IntPtr.Zero) throw new ArgumentNullException(nameof(callback));
            var receive = Marshal.GetDelegateForFunctionPointer<TextFunction>(callback);
            var bytes = Encoding.UTF8.GetBytes(json);
            var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try { receive(context, pinned.AddrOfPinnedObject(), bytes.Length); }
            finally { pinned.Free(); }
        }

        [UnmanagedCallersOnly]
        public static int ReadImportSingers(IntPtr callback, IntPtr context) => Guard("read import singers", () => {
            Task.WhenAny(loading).Wait();
            SendText(callback, context, ImportSingers.Catalog());
        });

        [UnmanagedCallersOnly]
        public static int ReadImportedSingers(IntPtr callback, IntPtr context) => Guard("read imported singers", () =>
            SendText(callback, context, importedSingers));

        // The embedded editor has no main window to receive Undo and Redo when no part is open.
        public static void BindEmptyEditorUndo(Control root, PianoRoll view) {
            root.AddHandler(InputElement.KeyDownEvent, (_, args) => {
                if (args.Handled || view.ViewModel.NotesViewModel.Part != null) return;
                if (TopLevel.GetTopLevel(root)?.FocusManager?.GetFocusedElement() is TextBox field
                    && field.IsEnabled && field.IsEffectivelyVisible && field.IsFocused) return;
                var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
                if (args.Key != Key.Z || (args.KeyModifiers != command && args.KeyModifiers != (command | KeyModifiers.Shift))) return;
                var before = new HashSet<UPart>(DocManager.Inst.Project.parts);
                if (args.KeyModifiers.HasFlag(KeyModifiers.Shift)) DocManager.Inst.Redo();
                else DocManager.Inst.Undo();
                var project = DocManager.Inst.Project;
                var part = project.parts.OfType<UVoicePart>().FirstOrDefault(part => !before.Contains(part));
                if (part != null) {
                    DocManager.Inst.ExecuteCmd(new LoadPartNotification(part, project, part.position));
                    view.AttachExpressions();
                }
                args.Handled = true;
            }, RoutingStrategies.Bubble);
        }

        [UnmanagedCallersOnly]
        public static int NewProject(IntPtr destination) => Guard("new project", () =>
            CreateProject(Utf8(destination) ?? throw new ArgumentNullException(nameof(destination))));

        public static void CreateProject(string destination) {
            if (File.Exists(destination)) throw new IOException($"\"{destination}\" already exists");
            var project = Core.Format.Ustx.Create();
            project.tracks.Clear();
            project.FilePath = destination;
            project.ustxVersion = Core.Format.Ustx.kUstxVersion;
            project.BeforeSave();
            try {
                WholeFile.Write(destination, Yaml.DefaultSerializer.Serialize(project), ".creating", replace: false);
            } finally {
                project.AfterSave();
            }
        }

        /// <summary>The managed part of <see cref="ImportProject"/>. It refuses a destination that exists, and the
        /// USTX appears whole or not at all.</summary>
        public static string Import(string source, string destination) {
            if (File.Exists(destination)) {
                throw new IOException($"\"{destination}\" already exists");
            }
            // The importer gives tracks installed singers, which Start may still be searching for when the
            // application imports. If the search failed, the tracks start without singers.
            Task.WhenAny(loading).Wait();
            // The phonemizer would answer the importer's requests through the open project.
            var project = DocManager.Inst.ReadWithoutPhonemizing(() => Core.Format.Formats.ReadProject(new[] { source }))
                ?? throw new InvalidDataException($"No project in \"{source}\"");
            if (Path.GetExtension(source).Equals(".svp", StringComparison.OrdinalIgnoreCase)) {
                ImportSingers.Select(project, File.ReadAllText(source));
                EmbeddedNoteEdits.MarkPitch(project);
            }
            project.ustxVersion = Core.Format.Ustx.kUstxVersion;
            project.FilePath = destination;
            project.BeforeSave();
            try {
                WholeFile.Write(destination, Yaml.DefaultSerializer.Serialize(project), ".importing", replace: false);
            } finally {
                project.AfterSave();
            }
            Log.Information($"Embedded OpenUtau imported {source} as {destination}");
            return ImportSingers.ReportOf(project);
        }

        /// <summary>Adds the tracks of a USTX, such as one <see cref="ImportProject"/> made, after the open project's
        /// tracks, as one step OpenUtau's Undo takes back. Its first track takes the name given, or the name numbered
        /// from 2 when a track has it. The function is then called once, on the main thread, before this returns, with
        /// the context, an ID <see cref="RemoveAddedTrack"/> finds that track by after it is renamed or moved, its number
        /// from 0, and its name in UTF-8 with its length in bytes, which lasts only for the call. Parts keep their ticks,
        /// and the open project keeps its tempo and time signatures, so the application adds only a project with the
        /// same tempo. Then, as opening a project does, offers to map each added track's voice colors and imported vocal
        /// modes onto its singer's. Fails while no project is open or one is still being read.</summary>
        [UnmanagedCallersOnly]
        public static int AddTrackFrom(IntPtr source, IntPtr name, IntPtr function, IntPtr context) => Guard("add track", () => {
            if (function == IntPtr.Zero) {
                throw new ArgumentNullException(nameof(function));
            }
            if (!Usable) {
                throw new InvalidOperationException("No project is open to add tracks to");
            }
            var added = AddTracks(Utf8(source) ?? throw new ArgumentNullException(nameof(source)),
                Utf8(name) ?? throw new ArgumentNullException(nameof(name)));
            Report(function, context, added, added.TrackNo);
        });

        /// <summary>As <see cref="AddTrackFrom"/>, and the first track takes the name given even when a track has it. The
        /// application knows a track by its name and voice, so a track it takes out and puts back keeps its name.</summary>
        [UnmanagedCallersOnly]
        public static int AddTrackNamed(IntPtr source, IntPtr name, IntPtr function, IntPtr context) => Guard("add track", () => {
            if (function == IntPtr.Zero) {
                throw new ArgumentNullException(nameof(function));
            }
            if (!Usable) {
                throw new InvalidOperationException("No project is open to add tracks to");
            }
            var added = AddTracksNamed(Utf8(source) ?? throw new ArgumentNullException(nameof(source)),
                Utf8(name) ?? throw new ArgumentNullException(nameof(name)));
            Report(function, context, added, added.TrackNo);
        });

        /// <summary>The managed part of <see cref="AddTrackFrom"/>. Returns the first track added.</summary>
        public static UTrack AddTracks(string source, string name) => AddTracksNamed(source, UnusedName(DocManager.Inst.Project, name));

        /// <summary>The managed part of <see cref="AddTrackNamed"/>. Returns the first track added.</summary>
        public static UTrack AddTracksNamed(string source, string name) {
            var project = DocManager.Inst.Project;
            // As for Import, the tracks' singers may still be being searched for.
            Task.WhenAny(loading).Wait();
            // The tracks' parts phonemize once they are in the open project, not as the file is read.
            var loaded = DocManager.Inst.ReadWithoutPhonemizing(() => Core.Format.Ustx.Load(source));
            if (loaded.tracks.Count == 0) {
                throw new InvalidDataException($"No tracks in \"{source}\"");
            }
            foreach (var (abbr, descriptor) in loaded.expressions) {
                project.expressions.TryAdd(abbr, descriptor);
            }
            int first = project.tracks.Count;
            loaded.tracks[0].TrackName = name;
            DocManager.Inst.StartUndoGroup("command.import.track");
            try {
                for (int i = 0; i < loaded.tracks.Count; ++i) {
                    var track = loaded.tracks[i];
                    track.AfterLoad(project);
                    track.TrackNo = first + i;
                    DocManager.Inst.ExecuteCmd(new AddTrackCommand(project, track));
                }
                foreach (var part in loaded.parts) {
                    part.trackNo += first;
                    // Notes and curves take the open project's expressions. A wave part keeps the path it found
                    // beside the file it came from.
                    if (part is UVoicePart) {
                        part.AfterLoad(project, project.tracks[part.trackNo]);
                    }
                    DocManager.Inst.ExecuteCmd(new AddPartCommand(project, part));
                }
            } finally {
                DocManager.Inst.EndUndoGroup();
            }
            for (int i = 0; i < loaded.tracks.Count; ++i) {
                DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(first + i, true));
            }
            EmbeddedMix.TracksChanged();
            Log.Information($"Embedded OpenUtau added {loaded.tracks.Count} tracks from {source} as {loaded.tracks[0].TrackName}");
            return loaded.tracks[0];
        }

        // The name, or the name numbered from 2, that none of the project's tracks has.
        static string UnusedName(UProject project, string name) {
            bool Taken(string candidate) => project.tracks.Any(t => t.TrackName == candidate);
            if (!Taken(name)) {
                return name;
            }
            for (int number = 2; ; ++number) {
                if (!Taken($"{name} {number}")) {
                    return $"{name} {number}";
                }
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void TrackFunction(IntPtr context, int id, int trackNo, IntPtr utf8, int length);

        // The IDs given to tracks, which stay with a track through renames, moves and OpenUtau's Undo and Redo, but
        // not into a project opened again from its file.
        static readonly ConditionalWeakTable<UTrack, object> ids = new();
        static int lastId;

        /// <summary>The track's ID, given when first asked for.</summary>
        public static int IdOf(UTrack track) => (int)ids.GetValue(track, _ => Interlocked.Increment(ref lastId));

        /// <summary>The open project's track with the ID, or null.</summary>
        public static UTrack? TrackWithId(int id) =>
            DocManager.Inst.Project?.tracks.FirstOrDefault(t => ids.TryGetValue(t, out var given) && (int)given == id);

        static void Report(IntPtr function, IntPtr context, UTrack track, int trackNo) {
            var receive = Marshal.GetDelegateForFunctionPointer<TrackFunction>(function);
            var name = Encoding.UTF8.GetBytes(track.TrackName + "\0");
            var pinned = GCHandle.Alloc(name, GCHandleType.Pinned);
            try {
                receive(context, IdOf(track), trackNo, pinned.AddrOfPinnedObject(), name.Length - 1);
            } finally {
                pinned.Free();
            }
        }

        /// <summary>Saves the track <see cref="AddTrackFrom"/> gave the ID, with its voice parts, as a USTX of its own
        /// at the destination, with the open project's tempo, time signatures and expressions, then removes it from the
        /// open project as one step OpenUtau's Undo takes back. <see cref="AddTrackFrom"/> adds it again from that file.
        /// The USTX appears whole or not at all, replacing any file there. The function is then called as
        /// <see cref="AddTrackFrom"/> calls it, with the number and name the track had. Does nothing, and calls nothing,
        /// when the open project no longer has the track.</summary>
        [UnmanagedCallersOnly]
        public static int RemoveAddedTrack(int id, IntPtr destination, IntPtr function, IntPtr context) => Guard("remove track", () => {
            if (function == IntPtr.Zero) {
                throw new ArgumentNullException(nameof(function));
            }
            if (!Usable) {
                throw new InvalidOperationException("No project is open to remove a track from");
            }
            var path = Utf8(destination) ?? throw new ArgumentNullException(nameof(destination));
            if (TrackWithId(id) is UTrack track) {
                int trackNo = track.TrackNo;
                SaveAndRemove(track, path);
                Report(function, context, track, trackNo);
            }
        });

        /// <summary>As <see cref="RemoveAddedTrack"/>, for the open project's track at the number, whichever way it got
        /// there: a part's singer may come from the project the app opened. Does nothing, and calls nothing, when the open
        /// project has no track at the number.</summary>
        [UnmanagedCallersOnly]
        public static int RemoveTrackNumbered(int trackNo, IntPtr destination, IntPtr function, IntPtr context) => Guard("remove track", () => {
            if (function == IntPtr.Zero) {
                throw new ArgumentNullException(nameof(function));
            }
            if (!Usable) {
                throw new InvalidOperationException("No project is open to remove a track from");
            }
            var path = Utf8(destination) ?? throw new ArgumentNullException(nameof(destination));
            if (SaveAndRemoveNumbered(trackNo, path) is UTrack track) {
                Report(function, context, track, trackNo);
            }
        });

        /// <summary>The managed part of <see cref="RemoveTrackNumbered"/>. Gives the track it removed, or null when the
        /// open project has no track at the number.</summary>
        public static UTrack? SaveAndRemoveNumbered(int trackNo, string destination) {
            var tracks = DocManager.Inst.Project.tracks;
            if (trackNo < 0 || trackNo >= tracks.Count) {
                return null;
            }
            var track = tracks[trackNo];
            SaveAndRemove(track, destination);
            return track;
        }

        /// <summary>The managed part of <see cref="RemoveAddedTrack"/>, for a track of the open project.</summary>
        public static void SaveAndRemove(UTrack track, string destination) {
            var project = DocManager.Inst.Project;
            // A copy of the whole project as it would be saved, less the other tracks and their parts.
            string whole;
            project.BeforeSave();
            try {
                whole = Yaml.DefaultSerializer.Serialize(project);
            } finally {
                project.AfterSave();
            }
            var alone = new Yaml().Deserialize<UProject>(whole);
            alone.tracks = new List<UTrack> { alone.tracks[track.TrackNo] };
            alone.voiceParts = (alone.voiceParts ?? new List<UVoicePart>()).Where(p => p.trackNo == track.TrackNo).ToList();
            alone.voiceParts.ForEach(p => p.trackNo = 0);
            alone.waveParts = new List<UWavePart>();
            alone.ustxVersion = Core.Format.Ustx.kUstxVersion;
            WholeFile.Write(destination, Yaml.DefaultSerializer.Serialize(alone), ".removing", replace: true);
            DocManager.Inst.StartUndoGroup("command.track.delete");
            try {
                DocManager.Inst.ExecuteCmd(new RemoveTrackCommand(project, track));
            } finally {
                DocManager.Inst.EndUndoGroup();
            }
            EmbeddedMix.TracksChanged();
            Log.Information($"Embedded OpenUtau removed track {track.TrackName}, saved as {destination}");
        }

        [UnmanagedCallersOnly]
        public static int ShowSingerMenu(int trackNo) => Guard("show singer menu", () => {
            ShowWhenUsable(() => {
                ShowTrack(trackNo);
                Dispatcher.UIThread.Post(() => trackBar?.ShowSingerMenu(trackNo), DispatcherPriority.Background);
                return true;
            });
        });

        [UnmanagedCallersOnly]
        public static int ReadShownTrack() => pianoRoll?.ViewModel.NotesViewModel.Part?.trackNo ?? -1;

        static IDisposable? renderHold;

        // The menus open on a later dispatcher turn, so a host that presses a key in one reads this first.
        [UnmanagedCallersOnly]
        public static int ReadSingerMenuOpen() => TrackBar.SingerMenuOpen ? 1 : 0;

        // A small edit can finish rendering before the host hears it began, so a host's check of what it does meanwhile
        // keeps the render waiting.
        [UnmanagedCallersOnly]
        public static int HoldRenders(int held) => Guard("hold renders", () => {
            if (held == 0) {
                renderHold?.Dispose();
                renderHold = null;
            } else {
                renderHold ??= PlaybackManager.Inst.HoldPreRender();
            }
        });

        [UnmanagedCallersOnly]
        public static int ShowAddSingerMenu() => Guard("show add singer menu", () => {
            ShowWhenUsable(() => {
                Dispatcher.UIThread.Post(() => trackBar?.ShowAddSingerMenu(), DispatcherPriority.Background);
                return true;
            });
        });

        /// <summary>Shows a track's first voice part in the piano roll.</summary>
        [UnmanagedCallersOnly]
        public static int OpenTrack(int trackNo) => Guard("open track", () => {
            ShowWhenUsable(() => {
                ShowTrack(trackNo);
                return true;
            });
        });

        /// <summary>Shows a track's notes in the piano roll, named by their start ticks from the project's start.
        /// It opens the part holding the first note found, scrolls as the application's SynthV script does, so the
        /// notes start a quarter of the way across, or near the left if they are wide, with their pitches centred, and
        /// selects them in place of the selection if <paramref name="select"/> isn't 0. Notes in other parts are left
        /// out. The ticks are read before this returns. Until the piano roll has a size, the scroll waits for one.
        /// Returns 0 once shown, or queued until OpenUtau is ready, 1 if it failed, and 2 if no tick names a note of
        /// the track.</summary>
        [UnmanagedCallersOnly]
        public static int ShowNotes(int trackNo, IntPtr ticks, int count, int select) {
            int result = 0;
            int failed = Guard("show notes", () => {
                if (count < 0 || count > 0 && ticks == IntPtr.Zero) {
                    throw new ArgumentException($"No ticks for {count} notes");
                }
                var starts = new int[count];
                if (count > 0) {
                    Marshal.Copy(ticks, starts, 0, count);
                }
                result = ShowWhenUsable(() => ShowNotesNow(trackNo, starts, select != 0)) ? 0 : 2;
            });
            return failed != 0 ? failed : result;
        }

        /// <summary>Shows a track's part under a tick from the project's start, or else the part ending last before
        /// it, or else its first part. Where parts overlap, it is the part OpenUtau's playback would open. A part
        /// already open stays where it is scrolled while the tick is in view, and otherwise centres on it; another
        /// opens centred on the tick, or as near it as the part reaches, once the piano roll has a size. Returns 0 once
        /// shown, or queued until OpenUtau is ready, 1 if it failed, and 2 if the track has no voice part.</summary>
        [UnmanagedCallersOnly]
        public static int ShowTrackAt(int trackNo, int tick) {
            int result = 0;
            int failed = Guard("show track at a tick", () => {
                result = ShowWhenUsable(() => ShowPartAt(trackNo, tick)) ? 0 : 2;
            });
            return failed != 0 ? failed : result;
        }

        /// <summary>Gives <paramref name="function"/> what OpenUtau sings, as UTF-8 JSON, with
        /// <paramref name="context"/> passed back to it, and returns 0. The JSON is described at
        /// <see cref="EmbeddedNotes.PhonemesJson"/>. The function is called once, on the main thread, before this
        /// returns. Its text belongs to OpenUtau and is valid only during the call, so copy what you keep. Its length
        /// is in bytes and leaves out the NUL that ends it. Until OpenUtau is ready the text is
        /// <c>{"pending":true,"tracks":[]}</c>. Returns 1, without calling the function, if it is null, or if OpenUtau
        /// is ready and this is called on another thread.</summary>
        [UnmanagedCallersOnly]
        public static int ReadPhonemes(IntPtr function, IntPtr context) => Guard("read phonemes", () => {
            if (function == IntPtr.Zero) {
                throw new ArgumentNullException(nameof(function));
            }
            if (ready && !Dispatcher.UIThread.CheckAccess()) {
                throw new InvalidOperationException("Phonemes are read on the main thread");
            }
            var receive = Marshal.GetDelegateForFunctionPointer<TextFunction>(function);
            if (Usable) {
                // An edit OpenUtau validates later would leave its part looking up to date until then.
                DocManager.Inst.FlushValidation();
            }
            var json = EmbeddedNotes.PhonemesJson(Usable ? DocManager.Inst.Project : null);
            var text = new byte[json.Length + 1];
            json.CopyTo(text, 0);
            var pinned = GCHandle.Alloc(text, GCHandleType.Pinned);
            try {
                receive(context, pinned.AddrOfPinnedObject(), json.Length);
            } finally {
                pinned.Free();
            }
        });

        // UTF-8 JSON note reads and conditional batch writes. Main thread; text lasts only for the callback.
        [UnmanagedCallersOnly]
        public static int ReadNoteEdits(IntPtr function, IntPtr context) => Guard("read editable notes", () => {
            if (!Usable || !Dispatcher.UIThread.CheckAccess()) throw new InvalidOperationException("The piano roll isn't ready");
            var selection = pianoRoll?.ViewModel.NotesViewModel.Selection.ToHashSet();
            SendNoteText(function, context, EmbeddedNoteEdits.Snapshot(DocManager.Inst.Project, n => selection?.Contains(n) == true));
        });

        // As ReadNoteEdits, with each note of the track also giving its state and each of its parts its pitch deviation curve,
        // which an edit to ApplyNoteEdits can bring them back from.
        [UnmanagedCallersOnly]
        public static int ReadNoteStates(int track, IntPtr function, IntPtr context) => Guard("read notes' states", () => {
            if (!Usable || !Dispatcher.UIThread.CheckAccess()) throw new InvalidOperationException("The piano roll isn't ready");
            var selection = pianoRoll?.ViewModel.NotesViewModel.Selection.ToHashSet();
            SendNoteText(function, context, EmbeddedNoteEdits.Snapshot(DocManager.Inst.Project, n => selection?.Contains(n) == true, track));
        });

        [UnmanagedCallersOnly]
        public static int ApplyNoteEdits(IntPtr request, IntPtr function, IntPtr context) => Guard("edit notes", () => {
            if (!Usable || !Dispatcher.UIThread.CheckAccess()) throw new InvalidOperationException("The piano roll isn't ready");
            var result = EmbeddedNoteEdits.Apply(DocManager.Inst.Project, Marshal.PtrToStringUTF8(request) ?? "");
            SendNoteText(function, context, result);
        });

        /// <summary>Gives phonemes the offsets <see cref="EmbeddedNoteEdits.OffsetCommands"/> reads from the request, as
        /// one step of OpenUtau's undo. Fails, changing nothing, when the request isn't that or OpenUtau isn't ready.</summary>
        [UnmanagedCallersOnly]
        public static int SetPhonemeOffsets(IntPtr request) => Guard("move phonemes", () => {
            if (!Usable || !Dispatcher.UIThread.CheckAccess()) throw new InvalidOperationException("The piano roll isn't ready");
            var commands = EmbeddedNoteEdits.OffsetCommands(DocManager.Inst.Project, Marshal.PtrToStringUTF8(request) ?? "")
                ?? throw new ArgumentException("That isn't a request for this project's phonemes", nameof(request));
            DocManager.Inst.StartUndoGroup("command.note.edit");
            try {
                foreach (var command in commands) DocManager.Inst.ExecuteCmd(command);
            } finally { DocManager.Inst.EndUndoGroup(); }
        });

        static void SendNoteText(IntPtr function, IntPtr context, string value) {
            var text = System.Text.Encoding.UTF8.GetBytes(value + "\0");
            var pinned = GCHandle.Alloc(text, GCHandleType.Pinned);
            try {
                Marshal.GetDelegateForFunctionPointer<TextFunction>(function)(context, pinned.AddrOfPinnedObject(), text.Length - 1);
            } finally { pinned.Free(); }
        }

        /// <summary>Takes the function OpenUtau tells of changes to, or null to stop. It is called on the main thread
        /// with 0 when what <see cref="ReadPhonemes"/> reports may have changed: when phonemes arrive, a project
        /// opens, or tracks, parts or notes change. It is called with 1 after an edit to the project, including Undo
        /// and Redo, so the application can tell each edit from the last, which <see cref="HasChanges"/> can't. It
        /// runs from the main thread's run loop, never within a call into OpenUtau, and a burst of changes is told
        /// once. Other numbers will tell of other changes, so ignore those you don't know.</summary>
        [UnmanagedCallersOnly]
        public static int SetListener(IntPtr function) => Guard("set listener", () => {
            var native = function == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<ListenerFunction>(function);
            Listen(native == null ? null : change => native(change));
        });

        /// <summary>The managed side of <see cref="SetListener"/>.</summary>
        public static void Listen(Action<int>? function) {
            listener = function;
            if (tellChanges == null) {
                tellChanges = new TellChanges();
                DocManager.Inst.AddSubscriber(tellChanges);
            }
        }

        /// <summary>
        /// Takes the function the project's snapshots go to in place of the DAW Integration, or null to stop. It is
        /// called on the main thread with UTF-8 JSON, valid only during the call, once OpenUtau is ready and again
        /// after each change, with nothing changed sent twice. The JSON has the project's <c>name</c> and whether it
        /// is <c>saved</c>, its <c>tracks</c> as the DAW Integration's <c>updateTracks</c> gives them, and its
        /// <c>parts</c> as <c>updatePartLayout</c> does. <c>song</c> is there after a change to the project and left
        /// out otherwise: its <c>tempos</c> as positions in ticks and bpm, its <c>timeSignatures</c> as bar positions,
        /// beats per bar and beat units, its <c>tracks</c> with each one's <c>name</c> and <c>singer</c> ID, and its
        /// voice <c>parts</c>, each with its <c>name</c>, <c>trackNo</c>, <c>position</c> and <c>duration</c> in ticks
        /// and its <c>notes</c>, each with its <c>position</c> in the part, <c>duration</c>, <c>tone</c> and
        /// <c>lyric</c>, as the USTX writes them. A part renders again after each edit to it. Until it has,
        /// it is listed with its last audio and <c>outdated</c> true, or left out if it has never rendered, and
        /// <c>rendering</c> counts it. If OpenUtau's render pass failed, <c>failed</c> counts the parts it left in
        /// place of <c>rendering</c> until another pass starts, as an edit, Undo or Redo starts one. The application's
        /// playback doesn't. A part whose audio is current has no <c>outdated</c>, and a part loses it once it has
        /// rendered, even with the same audio as before, so the snapshot still changes. A part with no notes to sing
        /// is left out. None is sent while <see cref="OpenProject"/> reads a project, and if it couldn't, the snapshots
        /// name its file as <c>unopened</c> until the next open or close. <see cref="ReadPartAudio"/> gives each
        /// part's audio by its hash.
        /// </summary>
        [UnmanagedCallersOnly]
        public static int SetMix(IntPtr function) => Guard("set mix", () => {
            var native = function == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<MixFunction>(function);
            EmbeddedMix.Listen(native == null ? null : json => {
                var text = Encoding.UTF8.GetBytes(json);
                var pinned = GCHandle.Alloc(text, GCHandleType.Pinned);
                try {
                    native(pinned.AddrOfPinnedObject(), text.Length);
                } finally {
                    pinned.Free();
                }
            });
        });

        /// <summary>Gives <paramref name="function"/> the audio of a part the last snapshot from <see cref="SetMix"/>
        /// names by its hash, with <paramref name="context"/> passed back to it. The audio is the part's window as
        /// <c>getAudio</c> gives it: stereo float samples, interleaved, at 44.1 kHz. The function is called once,
        /// before this returns, with the number of sample frames, and the samples are valid only during the call.
        /// Safe on any thread. Returns 0 once given, 2 if no part in the last snapshot has the hash or OpenUtau has since
        /// dropped some of its audio, and 1 if it failed.</summary>
        [UnmanagedCallersOnly]
        public static int ReadPartAudio(IntPtr hash, IntPtr function, IntPtr context) {
            int result = 0;
            int failed = Guard("read part audio", () => {
                var name = Utf8(hash) ?? throw new ArgumentNullException(nameof(hash));
                if (function == IntPtr.Zero) {
                    throw new ArgumentNullException(nameof(function));
                }
                result = EmbeddedMix.ReadAudio(name, out var samples);
                if (result != 0) {
                    return;
                }
                var receive = Marshal.GetDelegateForFunctionPointer<SamplesFunction>(function);
                var pinned = GCHandle.Alloc(samples, GCHandleType.Pinned);
                try {
                    receive(context, pinned.AddrOfPinnedObject(), samples.Length / DawAudio.Channels);
                } finally {
                    pinned.Free();
                }
            });
            return failed != 0 ? failed : result;
        }

        static EmbeddedShowcase? showcase;
        static string showcasePlan = "";

        /// <summary>Colours the piano roll as the application's UTF-8 JSON <see cref="HostTheme"/> says until the next
        /// call, or for null with the theme OpenUtau's preferences name. The preferences, which the standalone OpenUtau
        /// may share, keep their theme. Main thread, once OpenUtau has started.</summary>
        [UnmanagedCallersOnly]
        public static int SetTheme(IntPtr json) => Guard("set theme", () => UseTheme(Utf8(json)));

        /// <summary>The managed part of <see cref="SetTheme"/>. A theme it refuses leaves the colours as they were.</summary>
        public static void UseTheme(string? json) {
            App.HostTheme = json == null ? null : HostTheme.Parse(json, App.ThemeColorNames());
            App.SetTheme();
            if (!Core.Util.Preferences.Default.UseTrackColor) {
                ThemeManager.ChangePianorollColor(null);
            }
        }

        static bool trackBarVisible;

        /// <summary>Captures the roll before Stage placement. A nonzero flag hides editor chrome until EndShowcase.</summary>
        [UnmanagedCallersOnly]
        public static int BeginShowcase(int hideChrome) => Guard("begin showcase", () => {
            if (!ready || pianoRoll == null || showcase != null) throw new InvalidOperationException("Piano roll isn't ready");
            trackBarVisible = trackBar?.IsVisible ?? false;
            showcase = new EmbeddedShowcase(pianoRoll);
            showcase.Begin(hideChrome != 0);
            if (hideChrome != 0 && trackBar != null) trackBar.IsVisible = false;
        });

        /// <summary>Accepts the host's instance plan, using the Showcase script's tab-separated fields.</summary>
        [UnmanagedCallersOnly]
        public static int UpdateShowcase(IntPtr plan) => Guard("update showcase", () => {
            showcasePlan = Utf8(plan) ?? "";
        });

        /// <summary>Steers the roll and returns its canvas in the embedded editor's points as UTF-8 JSON.</summary>
        [UnmanagedCallersOnly]
        public static int ReadShowcase(double seconds, IntPtr function, IntPtr context) => Guard("read showcase", () => {
            if (showcase == null || editor == null) throw new InvalidOperationException("Stage hasn't begun");
            showcase.RequestFrame(showcasePlan, seconds, editor);
            var text = Encoding.UTF8.GetBytes(showcase.RenderedFrame);
            var pinned = GCHandle.Alloc(text, GCHandleType.Pinned);
            try {
                Marshal.GetDelegateForFunctionPointer<TextFunction>(function)(context, pinned.AddrOfPinnedObject(), text.Length);
            } finally { pinned.Free(); }
        });

        /// <summary>Restores the editor captured before Preview or Record, including its shown part and chrome.</summary>
        [UnmanagedCallersOnly]
        public static int EndShowcase() => Guard("end showcase", RestoreShowcase);

        static void RestoreShowcase() {
            var ending = showcase;
            showcase = null;
            showcasePlan = "";
            if (ending == null) return;
            try { ending.End(); }
            finally { if (trackBar != null) trackBar.IsVisible = trackBarVisible; }
        }

        /// <summary>Moves OpenUtau's playhead to the application's play head, in milliseconds from the project's start,
        /// as the DAW Integration's <c>playhead</c> does. Main thread.</summary>
        [UnmanagedCallersOnly]
        public static int SetPlayhead(double ms) => Guard("set playhead", () => {
            if (!ready) {
                return;
            }
            int tick = Math.Max(0, DocManager.Inst.Project.timeAxis.MsPosToTickPos(ms));
            // A parked play head reported again after rounding leaves OpenUtau's where it is.
            if (Math.Abs(tick - DocManager.Inst.playPosTick) >= DawManager.PlayheadEpsilonTicks) {
                DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(tick));
            }
        });

        /// <summary>Connects OpenUtau's DAW Integration to the server a discovery file names.</summary>
        [UnmanagedCallersOnly]
        public static int Connect(IntPtr discoveryFile) => Guard("connect", () => {
            var file = Utf8(discoveryFile) ?? throw new ArgumentNullException(nameof(discoveryFile));
            if (ready) {
                ConnectTo(file);
            } else {
                pendingServer = file;
            }
        });

        /// <summary>Takes the function OpenUtau's play, pause and play head moves go to in place of its own
        /// playback, as the application plays the song. It is called on the main thread with 0 to play or pause,
        /// 1 to pause, and 2 to move the play head to a time in milliseconds from the project's start.</summary>
        [UnmanagedCallersOnly]
        public static int SetTransport(IntPtr function) => Guard("set transport", () => {
            transport = function == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<TransportFunction>(function);
        });

        /// <summary>True if the application took the request.</summary>
        internal static bool PlayOrPause(int tick) {
            if (transport == null) {
                return false;
            }
            if (tick >= 0) {
                transport(seek, DocManager.Inst.Project.timeAxis.TickPosToMsPos(tick));
            }
            transport(playOrPause, 0);
            return true;
        }

        internal static bool Pause() {
            transport?.Invoke(pause, 0);
            return transport != null;
        }

        internal static void Seek(int tick) {
            transport?.Invoke(seek, DocManager.Inst.Project.timeAxis.TickPosToMsPos(tick));
        }

        /// <summary>The managed side of <see cref="OpenProject"/> once OpenUtau is ready, and of
        /// <see cref="OpenProjectCopy"/> given a <paramref name="copy"/>. A USTX opens once read on another thread, and
        /// any other format opens before this returns.</summary>
        public static void Open(string file, string? copy = null) {
            pendingProject = null;
            Unopened = null;
            var request = new object();
            opening = request;
            var source = copy ?? file;
            bool ustx;
            try {
                // WriteProjectCopy writes only USTX.
                ustx = copy != null || Core.Format.Formats.DetectProjectFormat(file) == Core.Format.ProjectFormats.Ustx;
            } catch (Exception) {
                // ReadProject then fails the same way, so the file is named unopened.
                ustx = false;
            }
            if (ustx) {
                // A long project takes a second or more to read, which would stop the application's window.
                Task.Run(() => Core.Format.Ustx.Read(source)).ContinueWith(read => Dispatcher.UIThread.Post(() =>
                    Finish(request, source, copy != null, () => Core.Format.Ustx.Install(read.Result, file))));
            } else {
                Finish(request, source, copy != null, () => Core.Format.Formats.ReadProject(new[] { source })
                    ?? throw new InvalidDataException($"No project in \"{source}\""));
            }
        }

        /// <summary>Opens the project <paramref name="read"/> gives, read from <paramref name="source"/>, or an empty
        /// one naming that unopened if it throws, unless a later open or a close replaced <paramref name="request"/>.
        /// A project read from a copy opens with changes unsaved. Then runs the call to show a track or notes that
        /// waited for it.</summary>
        static void Finish(object request, string source, bool copy, Func<UProject> read) {
            if (opening != request) {
                return;
            }
            opening = null;
            try {
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(read()));
                DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(-1, true));
                // OpenUtau's own flag for a project opened from a backup, which stays unsaved until it is saved.
                DocManager.Inst.Recovered = copy;
                Log.Information($"Embedded OpenUtau opened {source}");
            } catch (Exception e) {
                Log.Error(e, $"Embedded OpenUtau couldn't open {source}");
                Unopened = source;
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(Core.Format.Ustx.Create()));
                DocManager.Inst.Recovered = false;
            }
            RunPendingView();
        }

        /// <summary>Runs <paramref name="show"/>, a call to show a track or notes, and returns what it returns, if
        /// OpenUtau is usable. Otherwise it keeps the call in place of any earlier one until OpenUtau is ready and the
        /// project being opened has opened, and returns true.</summary>
        public static bool ShowWhenUsable(Func<bool> show) {
            if (Usable) {
                return show();
            }
            pendingView = () => show();
            return true;
        }

        static void RunPendingView() {
            var view = pendingView;
            pendingView = null;
            view?.Invoke();
        }

        static void ShowTrack(int trackNo) {
            var project = DocManager.Inst.Project;
            var part = project.parts.OfType<UVoicePart>().Where(p => p.trackNo == trackNo).OrderBy(p => p.position).FirstOrDefault();
            if (part == null || pianoRoll == null) {
                return;
            }
            DocManager.Inst.ExecuteCmd(new LoadPartNotification(part, project, part.position));
            pianoRoll.AttachExpressions();
        }

        static bool ShowPartAt(int trackNo, int tick) => pianoRoll != null && ShowPartIn(pianoRoll, trackNo, tick);

        static bool ShowNotesNow(int trackNo, int[] ticks, bool select) => pianoRoll != null && ShowNotesIn(pianoRoll, trackNo, ticks, select);

        /// <summary>The piano roll part of <see cref="ShowTrackAt"/>. False if the track has no voice part.</summary>
        public static bool ShowPartIn(PianoRoll pianoRoll, int trackNo, int tick, bool frameView = true) {
            var project = DocManager.Inst.Project;
            return ShowPartIn(pianoRoll, EmbeddedNotes.PartAt(project, trackNo, tick), tick, frameView);
        }

        internal static bool ShowPartIn(PianoRoll pianoRoll, UVoicePart? part, int tick, bool frameView) {
            var project = DocManager.Inst.Project;
            if (part == null) {
                return false;
            }
            var notesVm = pianoRoll.ViewModel.NotesViewModel;
            int at = Math.Clamp(tick, part.position, part.End) - part.position;
            bool opened = notesVm.Part != part;
            // Without a size the view's offset means nothing yet, so the tick centres whatever it shows.
            bool centre = opened || notesVm.Bounds.Width <= 0 || notesVm.Bounds.Height <= 0;
            if (opened) {
                DocManager.Inst.ExecuteCmd(new LoadPartNotification(part, project, part.position + at));
                pianoRoll.AttachExpressions();
            }
            // Loading centres the tick only if the piano roll already has a size. A part already open moves only when the
            // tick is out of view, since playback would otherwise page the view across to it.
            if (frameView) WhenSized(notesVm, part, () => {
                if (centre || at < notesVm.TickOffset || at >= notesVm.TickOffset + notesVm.ViewportTicks) {
                    double tickOffset = Math.Clamp(at - notesVm.ViewportTicks / 2, 0, Math.Max(0, part.Duration - notesVm.ViewportTicks));
                    notesVm.TickOffset = notesVm.ClampTickOffset(tickOffset);
                }
            });
            return true;
        }

        /// <summary>The piano roll part of <see cref="ShowNotes"/>. False if no tick names a note of the track.</summary>
        public static bool ShowNotesIn(PianoRoll pianoRoll, int trackNo, IReadOnlyList<int> ticks, bool select) {
            var project = DocManager.Inst.Project;
            var found = EmbeddedNotes.FindNotes(project, trackNo, ticks);
            if (found == null) {
                return false;
            }
            var (part, notes) = found.Value;
            var notesVm = pianoRoll.ViewModel.NotesViewModel;
            if (notesVm.Part != part) {
                DocManager.Inst.ExecuteCmd(new LoadPartNotification(part, project, part.position + notes[0].position));
                pianoRoll.AttachExpressions();
            }
            if (select) {
                notesVm.Selection.Select(notes);
                MessageBus.Current.SendMessage(new NotesSelectionEvent(notesVm.Selection));
            }
            WhenSized(notesVm, part, () => {
                var (tickOffset, trackOffset) = EmbeddedNotes.Placement(notes,
                    notesVm.ViewportTicks, notesVm.ViewportTracks, notesVm.HScrollBarMax, notesVm.VScrollBarMax);
                notesVm.TickOffset = notesVm.ClampTickOffset(tickOffset);
                notesVm.TrackOffset = trackOffset;
            });
            return true;
        }

        /// <summary>Scrolls the piano roll now if it has a size, otherwise once it has one, as when a call made
        /// before OpenUtau was ready runs before the piano roll is laid out. A scroll still waiting is dropped, and
        /// so is this one if another part opens first.</summary>
        static void WhenSized(NotesViewModel notesVm, UVoicePart part, Action scroll) {
            pendingScroll?.Dispose();
            pendingScroll = null;
            if (notesVm.Bounds.Width > 0 && notesVm.Bounds.Height > 0) {
                scroll();
                return;
            }
            IDisposable? waiting = null;
            waiting = notesVm.WhenAnyValue(x => x.Bounds).Subscribe(bounds => {
                // The first value, given as this subscribes, is the size it doesn't have yet.
                if (bounds.Width <= 0 || bounds.Height <= 0) {
                    return;
                }
                waiting?.Dispose();
                pendingScroll = null;
                if (notesVm.Part == part) {
                    scroll();
                }
            });
            pendingScroll = waiting;
        }

        static void ConnectTo(string file) {
            pendingServer = null;
            var info = JsonSerializer.Deserialize<DawServerInfo>(File.ReadAllText(file))
                ?? throw new InvalidDataException($"No server in {file}");
            var server = new DawServer(file, info);
            DawManager.Inst.ConnectAsync(server).ContinueWith(t => {
                if (t.IsFaulted) {
                    Log.Error(t.Exception?.Flatten(), $"Embedded OpenUtau couldn't connect to {server}");
                } else {
                    Log.Information($"Embedded OpenUtau connected to {server}");
                }
            });
        }

        /// <summary>Saves the project to its file if it has unsaved changes. Returns 1 if the project has no file
        /// or OpenUtau couldn't write it.</summary>
        [UnmanagedCallersOnly]
        public static int SaveProject() => Guard("save", () => {
            if (Usable && !DocManager.Inst.ChangesSaved && !Save()) {
                throw new IOException($"Couldn't save the project to \"{DocManager.Inst.Project.FilePath}\"");
            }
        });

        /// <summary>1 if the project has changes not yet saved to its file, otherwise 0.</summary>
        [UnmanagedCallersOnly]
        public static int HasChanges() => Usable && !DocManager.Inst.ChangesSaved ? 1 : 0;

        static bool HasFile => !string.IsNullOrEmpty(DocManager.Inst.Project.FilePath);

        /// <summary>Saves the project to its file, as OpenUtau's Save does. False if the project has no file or
        /// OpenUtau couldn't write it, which OpenUtau itself only reports in a message.</summary>
        public static bool Save() {
            if (!HasFile) {
                return false;
            }
            var save = new SaveProjectNotification("");
            DocManager.Inst.ExecuteCmd(save);
            return save.Saved;
        }

        /// <summary>Dialogs need an owner window that is showing, and the embedded piano roll has none, so a tiny
        /// transparent window at the piano roll's centre stands in, and dialogs centred on their owner open over the
        /// piano roll. It shows only while it owns a window. It hides once they have all closed, or straight after the
        /// caller's work if that opened none.</summary>
        public static Window DialogOwner() {
            dialogOwner ??= new Window {
                Width = 1,
                Height = 1,
                WindowDecorations = WindowDecorations.None,
                ShowInTaskbar = false,
                ShowActivated = false,
                Background = Brushes.Transparent,
                TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
            };
            if (!dialogOwner.IsVisible) {
                if (root != null && root.Bounds.Width > 0) {
                    dialogOwner.Position = root.PointToScreen(new Point(root.Bounds.Width / 2, root.Bounds.Height / 2));
                }
                dialogOwner.Show();
            }
            Dispatcher.UIThread.Post(HideDialogOwnerIfUnused, DispatcherPriority.Background);
            return dialogOwner;
        }

        static void HideDialogOwnerIfUnused() {
            if (dialogOwner == null || !dialogOwner.IsVisible) {
                return;
            }
            if (dialogOwner.OwnedWindows.Count == 0) {
                dialogOwner.Hide();
                return;
            }
            foreach (var window in dialogOwner.OwnedWindows) {
                window.Closed -= OnOwnedWindowClosed;
                window.Closed += OnOwnedWindowClosed;
            }
        }

        static void OnOwnedWindowClosed(object? sender, EventArgs e) {
            Dispatcher.UIThread.Post(HideDialogOwnerIfUnused, DispatcherPriority.Background);
        }
    }
}
