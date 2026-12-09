using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace ValheimCombatLog
{
    /// <summary>
    /// Appends one JSON object per line per combat event, and flushes to disk on a timer.
    ///
    /// Why a queue and not a direct write: this runs on the damage path, and a game that hitches
    /// while a mob connects would be a worse bug than any missing record. Records are built
    /// immediately (the game mutates its objects straight afterwards) but written by the Unity
    /// Update loop a few times a second.
    /// </summary>
    internal sealed class Recorder
    {
        private readonly Queue<string> _queue = new Queue<string>(256);
        private readonly object _gate = new object();

        private StreamWriter _writer;
        private string _path = "";
        private double _lastFlush;
        private double _lastPrune;
        private string _world = "world";
        private int _part;

        /// <summary>Raised once per failure, so the reason reaches the player instead of a silent log.</summary>
        public string LastError = "";

        public int Written;
        public int Dropped;

        /// <summary>Records abandoned because the queue was already full. Never allowed to grow
        /// without bound: a runaway queue would take the game down with it.</summary>
        private const int MaxQueued = 4096;

        public string Path
        {
            get { return _path; }
        }

        /// <summary>The world name of the current file, used for rotation naming.</summary>
        public string World
        {
            get { return _world; }
            set { _world = string.IsNullOrEmpty(value) ? "world" : value; }
        }

        /// <summary>The log for this session, in the game's own directory so it travels with a backup.</summary>
        public static string BuildPath(DateTime now, string worldName)
        {
            string root;
            try
            {
                root = System.IO.Path.Combine(BepInEx.Paths.GameRootPath, "CombatLog");
            }
            catch (Exception)
            {
                // If BepInEx cannot tell us where the game is, fall back to the current directory
                // rather than losing the session's records entirely.
                root = "CombatLog";
            }

            string stamp = now.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture);
            return System.IO.Path.Combine(root, Clean(worldName) + "-" + stamp + ".jsonl");
        }

        /// <summary>A world name is a user-controlled string and ends up in a file path.</summary>
        private static string Clean(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return "world";
            }

            StringBuilder builder = new StringBuilder(name.Length);
            char[] invalid = System.IO.Path.GetInvalidFileNameChars();
            foreach (char c in name)
            {
                bool bad = false;
                foreach (char v in invalid)
                {
                    if (c == v)
                    {
                        bad = true;
                        break;
                    }
                }

                builder.Append(bad || c == ' ' ? '_' : c);
            }

            string cleaned = builder.ToString().Trim();
            return cleaned.Length == 0 ? "world" : cleaned;
        }

        public void Open(string worldName)
        {
            Close();

            World = worldName;
            _part = 0;

            string path;
            try
            {
                path = BuildPath(DateTime.Now, World);
                string dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // FileShare.ReadWrite: the file can be tailed or copied while the game still holds
                // it open, which is the whole point of a log.
                _writer = OpenWriter(path);
                _path = path;
                LastError = "";
                Written = 0;
                Dropped = 0;
            }
            catch (Exception exception)
            {
                LastError = "Could not open a log file: " + exception.Message;
                _writer = null;
                _path = "";
            }
        }

        private static StreamWriter OpenWriter(string path)
        {
            FileStream stream = new FileStream(
                path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            return new StreamWriter(stream, new UTF8Encoding(false));
        }

        public void Enqueue(string json)
        {
            lock (_gate)
            {
                if (_queue.Count >= MaxQueued)
                {
                    _queue.Dequeue();
                    Dropped++;
                }

                _queue.Enqueue(json);
            }
        }

        /// <summary>Called from the plugin's Update. Drains the queue and flushes on an interval.</summary>
        public void Tick(double now)
        {
            if (_writer == null)
            {
                return;
            }

            List<string> batch = null;
            lock (_gate)
            {
                if (_queue.Count > 0)
                {
                    batch = new List<string>(_queue.Count);
                    while (_queue.Count > 0)
                    {
                        batch.Add(_queue.Dequeue());
                    }
                }
            }

            if (batch != null)
            {
                try
                {
                    foreach (string line in batch)
                    {
                        _writer.WriteLine(line);
                        Written++;
                    }
                }
                catch (Exception exception)
                {
                    LastError = "Write failed: " + exception.Message;
                    Close();
                    return;
                }
            }

            if (now - _lastFlush >= 1d)
            {
                _lastFlush = now;
                try
                {
                    _writer.Flush();
                }
                catch (Exception exception)
                {
                    LastError = "Flush failed: " + exception.Message;
                    Close();
                }
            }

            if (now - _lastPrune >= 30d)
            {
                _lastPrune = now;

                // A long session left open would grow without bound. Rotation happens only when the
                // queue is empty, so it never lands in the middle of a burst of damage.
                try
                {
                    if (_writer.BaseStream.Length > Plugin.MaxFileBytes)
                    {
                        Rotate();
                    }
                }
                catch (Exception)
                {
                    // A length check is best-effort; never let it break recording.
                }
            }
        }

        /// <summary>Starts a fresh file when the current one grows past the configured size.</summary>
        private void Rotate()
        {
            _part++;
            string path = BuildPath(DateTime.Now, World + "_part" + _part.ToString(CultureInfo.InvariantCulture));
            try
            {
                _writer.Flush();
                _writer.Dispose();
                _writer = OpenWriter(path);
                _path = path;
            }
            catch (Exception exception)
            {
                LastError = "Rotate failed: " + exception.Message;
                _writer = null;
            }
        }

        public void Close()
        {
            lock (_gate)
            {
                _queue.Clear();
            }

            if (_writer == null)
            {
                return;
            }

            try
            {
                _writer.Flush();
                _writer.Dispose();
            }
            catch (Exception)
            {
                // Closing on the way out; nothing useful is left to do with a failure here.
            }

            _writer = null;

            // The path is cleared with the writer on purpose. Emit() reopens only when Path is
            // empty, so leaving it populated meant that after any Close() that was not a plugin
            // destroy - i.e. a failed flush - the writer stayed null and every later hit was
            // queued and never written, while heal and pet records kept the file looking alive.
            // A stalled writer has to be recoverable, so a closed writer forgets its path.
            _path = "";
        }
    }
}
