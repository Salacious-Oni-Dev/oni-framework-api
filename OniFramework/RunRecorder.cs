using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

namespace OniFramework
{
    /// <summary>
    /// Records a harness run to disk as a frame sequence that
    /// an image-sequence encoder (such as ffmpeg) turns into an .mp4, so a run can be
    /// replayed and shown rather than re-run.
    ///
    /// Opt-in via <c>--record</c>, with optional <c>--record-fps N</c>, <c>--record-quality N</c>,
    /// <c>--record-width N</c> and <c>--record-height N</c>. Mod 1's original spelling,
    /// <c>--mod1-record</c> and its <c>--mod1-record-*</c> options, is kept as an alias: every
    /// older recorded runner passes it.
    ///
    /// The recorder lives in the framework, not in Mod 1, so any mod's rig can be recorded without
    /// loading Mod 1, which changes the physics on screen. The framework wires the narrator's REC
    /// badge and RigDiagnostics' frame hooks itself.
    ///
    /// WHY IN-GAME FRAME CAPTURE RATHER THAN AN EXTERNAL SCREEN RECORDER. An external recorder
    /// (OBS, ffmpeg's gdigrab) captures a WINDOW: it records whatever is on top, drops out when
    /// the game is occluded or minimised, and needs the window focused and a human to start it.
    /// These runs are launched unattended by a run script and routinely sit behind other
    /// windows. Capturing from inside the game removes every one of those failure modes and, more
    /// usefully, ties the recording to the RUN rather than to wall-clock: the frames exist because
    /// the harness was executing, so a hitching or slow-loading game produces a coherent replay
    /// instead of a desynchronised one.
    ///
    /// WHY <c>CaptureScreenshotAsTexture</c> AND NOT <c>CaptureScreenshot</c>. The existing
    /// screenshot demos in this mod use <c>ScreenCapture.CaptureScreenshot(path)</c>, which is
    /// right for one still: it writes a lossless PNG and defers to the end of the frame. For a
    /// sequence it is the wrong tool -- PNG at this project's real capture resolution
    /// (2542x1351, measured) is several MB per frame, so a three-minute run would be gigabytes,
    /// and the call gives no control over WHEN the file lands. Grabbing the texture instead lets
    /// this encode JPEG (roughly an order of magnitude smaller, and a video codec is going to
    /// re-quantise it anyway) and lets the disk write move off the main thread.
    ///
    /// WHY THE CAPTURE HAPPENS AFTER <c>WaitForEndOfFrame</c>. That is the only point at which
    /// the backbuffer holds the finished frame including IMGUI. It is also exactly what makes
    /// <see cref="DemoNarrator"/> work for this purpose: the narration is composited before the
    /// grab, so it is burned into the recording rather than being a separate overlay that has to
    /// be re-added in an editor.
    ///
    /// TIMING IS RECORDED, NOT ASSUMED. Frames are captured on a realtime cadence, but a game
    /// that hitches will miss some. Rather than let the encoder assume a uniform frame rate and
    /// silently produce a replay that drifts out of step with the run, each frame's real duration
    /// is appended to an ffmpeg concat list as it is written. The list is appended incrementally
    /// so that a run killed mid-flight still leaves an encodable sequence, minus at most its last
    /// line.
    /// </summary>
    public class RunRecorder : MonoBehaviour
    {
        private const string Prefix = "[OniFramework] RECORD: ";

        /// <summary>
        /// Default cadence. Chosen against the two real constraints rather than a round number:
        /// the JPEG encode is a main-thread stall of order ten milliseconds at this resolution,
        /// and these runs hold each phase for seconds at a time, so nothing in the subject matter
        /// moves fast enough to need more. Overridable with <c>--record-fps</c>.
        /// </summary>
        private const int DefaultFps = 10;

        private const int DefaultQuality = 70;

        /// <summary>
        /// Back-pressure limit on the writer queue. If the disk cannot keep up, the capture loop
        /// skips frames rather than letting the queue grow without bound -- a recorder that
        /// exhausts memory would take the run down with it, which is strictly worse than a
        /// recording with a gap in it.
        /// </summary>
        private const int MaxQueuedFrames = 24;

        public static bool IsRecording { get; private set; }

        public static int FramesWritten;

        public static int TargetFps { get; private set; }

        /// <summary>
        /// Set by <see cref="Arm"/> when a scenario has aimed the camera and is ready to be
        /// recorded. See Update for why capture waits for it.
        /// </summary>
        public static bool Armed { get; private set; }

        /// <summary>
        /// How long capture will wait to be armed before starting anyway, so a recording run that
        /// contains no scenario is unaffected.
        /// </summary>
        private const float ArmGraceSeconds = 25f;

        private static float firstSeenRealtime;

        /// <summary>
        /// True when this run has a scenario in it at all: any <c>--mod*</c> flag that is not one
        /// of the recorder's own options, or a canvas rig armed through <see cref="BlueprintRig"/>
        /// (whose flags need not start with <c>--mod</c>: <c>--fx-probe</c>,
        /// <c>--backwards-showcase</c>). A run without either never waits to be armed.
        /// </summary>
        private static bool WaitingForScenario
        {
            get
            {
                if (!string.IsNullOrEmpty(BlueprintRig.ArmedRigTag))
                {
                    return true;
                }
                string[] args = Environment.GetCommandLineArgs();
                foreach (string arg in args)
                {
                    if (arg != null && arg.StartsWith("--mod") && !arg.StartsWith("--mod1-record"))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        /// <summary>The flags that switch the recorder on: the generic one, then Mod 1's original.</summary>
        public static readonly string[] Flags = { "--record", "--mod1-record" };

        private static bool installed;

        private static bool added;

        /// <summary>
        /// Called once from the framework's own OnLoad. When <see cref="Flags"/> is on the command
        /// line it wires the three consumers of the recorder's state that live in the framework
        /// (the narrator's REC badge, the narrator's StartRecording, and RigDiagnostics' sidecar
        /// directory and frame index) and adds the recorder on the first game load, from
        /// <see cref="GameEvents.GameSpawned"/>, which is where Mod 1 registered it before the
        /// move. Once, not per load: the recorder's object is DontDestroyOnLoad and a second one
        /// would capture every frame twice. With no flag nothing is added and the hooks stay null,
        /// which is how every one of those consumers already reads "not recording".
        /// </summary>
        internal static void Install()
        {
            if (installed)
            {
                return;
            }
            installed = true;
            if (!RigRegistry.AnyFlag(Flags))
            {
                return;
            }
            GameEvents.GameSpawned += () =>
            {
                if (added)
                {
                    return;
                }
                added = RigRegistry.Register<RunRecorder>("OniFrameworkRunRecorder", ConfigureFromCommandLine, Flags);
            };
            DemoNarrator.RecorderStatusHook = () => new DemoNarrator.RecorderStatus
            {
                IsRecording = IsRecording,
                FramesWritten = FramesWritten,
                TargetFps = TargetFps,
            };
            DemoNarrator.StartRecordingHook = Arm;
            RigDiagnostics.RecordingDirectoryHook = () => OutputDirectory;
            RigDiagnostics.FrameIndexHook = () => CapturedFrames;
            RigDiagnostics.KeepFrameHook = RequestKeepNextFrame;
        }

        /// <summary>
        /// Reads one integer option under its generic name (<c>--record-x</c>) or, failing that,
        /// Mod 1's original (<c>--mod1-record-x</c>).
        /// </summary>
        private static int ReadRecordOption(string[] args, string suffix, int fallback, int min, int max)
        {
            int generic = ReadIntOption(args, "--record-" + suffix, int.MinValue, int.MinValue, int.MaxValue);
            if (generic != int.MinValue)
            {
                return Mathf.Clamp(generic, min, max);
            }
            return ReadIntOption(args, "--mod1-record-" + suffix, fallback, min, max);
        }

        /// <summary>
        /// Lets capture begin. Wired to <see cref="DemoNarrator.StartRecordingHook"/> by
        /// <see cref="Install"/>, so any scenario in any mod can order its own recording without
        /// knowing this type exists.
        /// </summary>
        public static void Arm()
        {
            Armed = true;
        }

        /// <summary>Default capture size for a recorded run: 1080p, and exactly 16:9.</summary>
        private const int DefaultCaptureWidth = 1920;
        private const int DefaultCaptureHeight = 1080;

        /// <summary>
        /// Puts the player in a window of the size this recording wants.
        ///
        /// The game does not take Unity's own <c>-screen-width</c>/<c>-screen-height</c> arguments:
        /// it applies its own saved display settings on startup, so a run launched for recording
        /// came up full-screen at the desktop's resolution whatever the command line said. Setting
        /// it here, from inside the run, is the only thing that actually holds. A recording also
        /// wants a KNOWN frame size rather than whatever monitor it happened to run on, because the
        /// watermark mask and every later crop are fractions of the frame.
        ///
        /// The window is deliberately NOT put back at the end of the run. The game saves whatever
        /// size it is resized to, so leaving it means the NEXT launch already starts windowed at
        /// this size: every frame of a run is captured at it, not just the frames after the switch,
        /// and a recording run no longer takes over the whole screen while it plays.
        ///
        /// Overridable with <c>--record-width</c> / <c>--record-height</c>.
        /// </summary>
        /// <returns>true when the resolution was changed, which takes effect next frame.</returns>
        private static bool ApplyCaptureResolution()
        {
            string[] args = Environment.GetCommandLineArgs();
            int width = ReadRecordOption(args, "width", DefaultCaptureWidth, 640, 7680);
            int height = ReadRecordOption(args, "height", DefaultCaptureHeight, 360, 4320);

            if (Screen.width == width && Screen.height == height && !Screen.fullScreen)
            {
                return false;
            }

            int wasWidth = Screen.width;
            int wasHeight = Screen.height;
            bool wasFullScreen = Screen.fullScreen;
            Screen.SetResolution(width, height, false);
            Debug.Log(Prefix + $"capture resolution {width}x{height} windowed "
                + $"(was {wasWidth}x{wasHeight}, fullScreen {wasFullScreen})");
            return true;
        }

        /// <summary>Fraction of the frame's width the watermark mask covers, from the right.</summary>
        private const float WatermarkWidthFraction = 0.09f;

        /// <summary>Fraction of the frame's height the watermark mask covers, from the bottom.</summary>
        private const float WatermarkHeightFraction = 0.022f;

        /// <summary>
        /// Paints out Unity's "Development Build" watermark before the frame is encoded.
        ///
        /// CaptureScreenshotAsTexture takes the backbuffer, which is exactly why the narration
        /// overlay appears in a recording -- and it brings the player's own watermark with it.
        /// Masking HERE rather than drawing a box over the finished video means those pixels are
        /// never written to a file at any point, so no later compression carries a ghost of the
        /// text. The rect is a fraction of the frame, not a pixel count, because the watermark is
        /// anchored to the corner and scales with whatever resolution the run was recorded at.
        /// The texture's origin is the BOTTOM-left, so the bottom row is y = 0.
        /// </summary>
        private static void MaskDevelopmentWatermark(Texture2D frame)
        {
            if (frame == null)
            {
                return;
            }

            int w = Mathf.CeilToInt(frame.width * WatermarkWidthFraction);
            int h = Mathf.CeilToInt(frame.height * WatermarkHeightFraction);
            if (w <= 0 || h <= 0 || w > frame.width || h > frame.height)
            {
                return;
            }

            var fill = new Color32[w * h];
            for (int i = 0; i < fill.Length; i++)
            {
                fill[i] = new Color32(0, 0, 0, 255);
            }
            frame.SetPixels32(frame.width - w, 0, w, h, fill);
            frame.Apply(false);
        }

        private static string outputDirectory;

        private int quality = DefaultQuality;
        private bool started;
        private volatile bool stopping;

        private Thread writerThread;
        private readonly Queue<QueuedFrame> writeQueue = new Queue<QueuedFrame>();
        private readonly object queueLock = new object();
        private int droppedFrames;
        // keep_*.jpg copies among FramesWritten: they are files, not video frames, so the
        // stopped line reports them apart from the frames the encoder will find.
        private int keepCopiesWritten;

        private struct QueuedFrame
        {
            public string Path;
            public byte[] Jpeg;
            public bool KeepCopy;
            public string ConcatLine;

            /// <summary>
            /// One JSON Lines record of where world cells landed in THIS frame's pixels, captured
            /// on the main thread (the camera cannot be read off the writer thread) and carried
            /// across with the bytes. Without it a frame is only pixels: nothing in it says which
            /// cell is where, so a fault reported by cell coordinate cannot be located in it.
            /// </summary>
            public string GeometryLine;
        }

        /// <summary>
        /// Where this run is writing. Read by <see cref="RigDiagnostics"/> so its sidecars land
        /// beside the frames they refer to; null until recording actually starts.
        /// </summary>
        public static string OutputDirectory => outputDirectory;

        /// <summary>
        /// The index of the most recently CAPTURED frame, which is what a diagnostic finding should
        /// be attributed to. Deliberately not FramesWritten: that lags by however deep the writer
        /// queue is (up to MaxQueuedFrames), so a fault detected now would be filed against a frame
        /// captured some way back, and the crop taken from it would show the wrong moment.
        /// </summary>
        public static int CapturedFrames;

        private static readonly UTF8Encoding NoBomUtf8 = new UTF8Encoding(false);

        /// <summary>
        /// Set by <see cref="RigDiagnostics"/> when it finds a NEW fault: the next captured frame is
        /// also written under a `keep_` name.
        ///
        /// The point is surviving the encoder. encode-run-video.sh deletes `frame_*.jpg` once it
        /// has an .mp4 -- correct, since a recording is hundreds of megabytes of JPEGs -- but that
        /// also destroys the evidence every diagnostics.jsonl entry points at. `keep_*.jpg` does
        /// not match that pattern, so the few frames that actually show a fault outlive the bulk.
        ///
        /// A plain bool rather than a queue: the request is "the next frame will do", and two
        /// faults found in the same scan want the same frame, not two copies of it.
        /// </summary>
        private static volatile bool keepNextFrame;

        public static void RequestKeepNextFrame()
        {
            keepNextFrame = true;
        }

        /// <summary>
        /// Reads the recorder's own command-line options, at registration and before the first
        /// frame it might capture (<see cref="RigRegistry.Register{T}(string, Action{T}, string[])"/>).
        /// </summary>
        private static void ConfigureFromCommandLine(RunRecorder recorder)
        {
            string[] args = Environment.GetCommandLineArgs();
            recorder.SetFps(ReadRecordOption(args, "fps", DefaultFps, 1, 60));
            recorder.quality = ReadRecordOption(args, "quality", DefaultQuality, 10, 100);
        }

        private void SetFps(int fps)
        {
            TargetFps = fps;
        }

        private static int ReadIntOption(string[] args, string name, int fallback, int min, int max)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] != name)
                {
                    continue;
                }
                if (int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out int parsed))
                {
                    return Mathf.Clamp(parsed, min, max);
                }
            }
            return fallback;
        }

        private void Update()
        {
            // Same "wait for a real world" gate every rig harness uses: Grid.CellCount
            // is zero until a save is actually loaded, and capturing the main menu is not what
            // anyone asked for.
            if (started || Grid.CellCount <= 0)
            {
                return;
            }

            // WAIT FOR THE SCENARIO TO AIM THE CAMERA. A run used to start capturing the instant a
            // world loaded, which meant the opening seconds of every recording were whatever the
            // save happened to be looking at, before the rig was stamped or the camera moved onto
            // it. Scenarios now call OniFramework.DemoNarrator.StartRecording() once the camera is
            // aimed and before the test proper begins, which arms this.
            //
            // The grace window is what keeps this from changing behaviour for a plain recording
            // run with no scenario in it: if nothing arms the recorder within it, capture starts
            // anyway. A run with no scenario in it (see WaitingForScenario) does not wait at all.
            // The grace window is measured from the first frame with a loaded world, so the clock is
            // started before it is compared.
            if (!Armed && WaitingForScenario)
            {
                if (firstSeenRealtime <= 0f)
                {
                    firstSeenRealtime = Time.realtimeSinceStartup;
                }
                if (Time.realtimeSinceStartup - firstSeenRealtime < ArmGraceSeconds)
                {
                    return;
                }
            }

            started = true;
            StartCoroutine(RecordCoroutine());
        }

        private IEnumerator RecordCoroutine()
        {
            if (TargetFps <= 0)
            {
                TargetFps = DefaultFps;
            }

            if (ApplyCaptureResolution())
            {
                // Screen.SetResolution lands at the END of the frame, so Screen.width still reads
                // the old size until one has passed -- and the manifest below reads Screen.width.
                // The first manifest written this way claimed 2560x1440 for a 1920x1080 recording.
                yield return null;
            }

            string stamp = System.DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            outputDirectory = Path.Combine(RigSaves.RecordingsFolder(), stamp);
            Directory.CreateDirectory(outputDirectory);

            // Written up front, not at the end: a run that crashes or is killed still leaves the
            // encoder everything it needs to know about the sequence.
            File.WriteAllText(Path.Combine(outputDirectory, "manifest.txt"),
                "fps=" + TargetFps.ToString(CultureInfo.InvariantCulture) + "\n"
                + "quality=" + quality.ToString(CultureInfo.InvariantCulture) + "\n"
                + "width=" + Screen.width.ToString(CultureInfo.InvariantCulture) + "\n"
                + "height=" + Screen.height.ToString(CultureInfo.InvariantCulture) + "\n"
                + "started=" + System.DateTime.Now.ToString("O", CultureInfo.InvariantCulture) + "\n"
                + "args=" + string.Join(" ", Environment.GetCommandLineArgs()) + "\n",
                Encoding.UTF8);

            writerThread = new Thread(WriterLoop)
            {
                Name = "OniFrameworkRunRecorderWriter",
                IsBackground = true,
            };
            writerThread.Start();

            IsRecording = true;
            FramesWritten = 0;
            keepCopiesWritten = 0;
            Application.quitting += Stop;

            Debug.Log(Prefix + $"recording to {outputDirectory} at {TargetFps} fps, "
                + $"JPEG quality {quality}, {Screen.width}x{Screen.height}");

            float interval = 1f / TargetFps;
            float nextCapture = Time.realtimeSinceStartup;
            float lastCapture = Time.realtimeSinceStartup;
            int index = 0;

            while (!stopping)
            {
                // Every frame, because CaptureScreenshotAsTexture is only valid here -- the wait
                // itself is what puts this after rendering, so it cannot be replaced with a
                // WaitForSecondsRealtime of the interval.
                yield return new WaitForEndOfFrame();
                if (stopping) break; // Stop may release presentation while this coroutine waits.

                float now = Time.realtimeSinceStartup;
                if (now < nextCapture)
                {
                    continue;
                }
                // Advance from the DEADLINE rather than from now, so a slow frame does not push
                // the whole schedule permanently late; clamped so a long stall (a save load) does
                // not then try to catch up with a burst of back-to-back captures.
                nextCapture = Mathf.Max(now, nextCapture + interval);

                int queued;
                lock (queueLock)
                {
                    queued = writeQueue.Count;
                }
                if (queued >= MaxQueuedFrames)
                {
                    droppedFrames++;
                    continue;
                }

                Texture2D frame = null;
                byte[] jpeg;
                try
                {
                    frame = ScreenCapture.CaptureScreenshotAsTexture();
                    MaskDevelopmentWatermark(frame);
                    jpeg = frame.EncodeToJPG(quality);
                }
                catch (Exception e)
                {
                    Debug.Log(Prefix + "frame capture failed, stopping recorder: " + e.Message);
                    break;
                }
                finally
                {
                    if (frame != null)
                    {
                        // Destroy, not DestroyImmediate: this runs from a coroutine, and the
                        // texture is a plain runtime object with no scene ties.
                        UnityEngine.Object.Destroy(frame);
                    }
                }

                if (jpeg == null || jpeg.Length == 0)
                {
                    continue;
                }

                index++;
                string name = "frame_" + index.ToString("000000", CultureInfo.InvariantCulture) + ".jpg";

                // Measured per frame rather than once per run, because the camera moves: a rig
                // that pans or zooms mid-run would otherwise have every crop after the move
                // pointing at the wrong tiles.
                FrameGeometry geometry = FrameGeometry.Capture();
                string geometryLine = geometry.Valid
                    ? geometry.ToJson(index, name, now,
                        GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f) + "\n"
                    : null;
                float duration = Mathf.Clamp(now - lastCapture, 1f / 240f, 5f);
                lastCapture = now;

                // ffmpeg's concat demuxer form. Single-quoted names are safe here because the
                // names are generated, not user-supplied.
                string concatLine = "file '" + name + "'\nduration "
                    + duration.ToString("F4", CultureInfo.InvariantCulture) + "\n";

                lock (queueLock)
                {
                    writeQueue.Enqueue(new QueuedFrame
                    {
                        Path = Path.Combine(outputDirectory, name),
                        Jpeg = jpeg,
                        ConcatLine = concatLine,
                        GeometryLine = geometryLine,
                    });

                    // The same bytes under a name the encoder's delete pattern does not match.
                    // No concat line and no geometry line: this copy must not appear twice in the
                    // video, and its geometry is already recorded against the frame it duplicates.
                    if (keepNextFrame)
                    {
                        keepNextFrame = false;
                        writeQueue.Enqueue(new QueuedFrame
                        {
                            Path = Path.Combine(outputDirectory,
                                "keep_" + index.ToString("000000", CultureInfo.InvariantCulture) + ".jpg"),
                            Jpeg = jpeg,
                            KeepCopy = true,
                            ConcatLine = null,
                            GeometryLine = null,
                        });
                    }

                    Monitor.Pulse(queueLock);
                }
                CapturedFrames = index;
            }

            Stop();
        }

        /// <summary>
        /// Drains the queue on its own thread. Only the file write lives here: Unity's image
        /// conversion is not documented as thread-safe, so the encode stays on the main thread and
        /// what crosses the boundary is a plain byte array.
        /// </summary>
        private void WriterLoop()
        {
            string concatPath = Path.Combine(outputDirectory, "frames.txt");
            string geometryPath = Path.Combine(outputDirectory, "frames.jsonl");
            while (true)
            {
                QueuedFrame item;
                lock (queueLock)
                {
                    while (writeQueue.Count == 0)
                    {
                        if (stopping)
                        {
                            return;
                        }
                        Monitor.Wait(queueLock, 200);
                    }
                    item = writeQueue.Dequeue();
                }

                try
                {
                    File.WriteAllBytes(item.Path, item.Jpeg);
                    if (item.ConcatLine != null)
                    {
                        File.AppendAllText(concatPath, item.ConcatLine, Encoding.ASCII);
                    }
                    if (item.GeometryLine != null)
                    {
                        // No BOM: Encoding.UTF8 writes one on the first append, which would sit
                        // in front of frame 1's JSON object and make that line unparseable.
                        File.AppendAllText(geometryPath, item.GeometryLine, NoBomUtf8);
                    }
                    Interlocked.Increment(ref FramesWritten);
                    if (item.KeepCopy)
                    {
                        Interlocked.Increment(ref keepCopiesWritten);
                    }
                }
                catch (Exception e)
                {
                    Debug.Log(Prefix + "frame write failed: " + e.Message);
                }
            }
        }

        /// <summary>
        /// Ends the recording and flushes what is still queued. Safe to call more than once --
        /// it is wired to both <c>Application.quitting</c> and <c>OnDestroy</c>, because a harness
        /// that ends with <c>Application.Quit()</c> and one that simply tears the scene down are
        /// both normal ways for these runs to finish.
        /// </summary>
        public void Stop()
        {
            if (!IsRecording)
            {
                return;
            }
            IsRecording = false;
            NarratorPresentation.Release();
            stopping = true;

            lock (queueLock)
            {
                Monitor.PulseAll(queueLock);
            }

            if (writerThread != null)
            {
                // Bounded: a recorder must never be the reason the process fails to exit. Any
                // frames still queued past this point are lost, which is a strictly better
                // outcome than a hung quit.
                writerThread.Join(TimeSpan.FromSeconds(10));
                writerThread = null;
            }

            // "stopped -- N frames written" stays the line's start (rig runners match it); N is now
            // the video frames alone, and the keep_*.jpg copies, also files on disk, follow apart.
            int keepCopies = Volatile.Read(ref keepCopiesWritten);
            Debug.Log(Prefix + $"stopped -- {FramesWritten - keepCopies} frames written"
                + (keepCopies > 0 ? $" (+{keepCopies} keep_*.jpg copies)" : string.Empty)
                + $" to {outputDirectory}"
                + (droppedFrames > 0 ? $" ({droppedFrames} dropped to keep up)" : string.Empty));
            Debug.Log(Prefix + "encode the frames with an image-sequence encoder such as ffmpeg");
        }

        private void OnDestroy()
        {
            Application.quitting -= Stop;
            Stop();
        }
    }
}
