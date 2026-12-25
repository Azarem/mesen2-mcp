using Mesen.Interop;
using Mesen.Tas;
using ReactiveUI.Fody.Helpers;
using System;
using System.Linq;

namespace Mesen.ViewModels
{
	public class TasPlayerViewModel : ViewModelBase
	{
		[Reactive] public string MoviePath { get; set; } = "";
		[Reactive] public string GameName { get; set; } = "";
		[Reactive] public string Author { get; set; } = "";
		[Reactive] public string Length { get; set; } = "";
		[Reactive] public string Rerecords { get; set; } = "";
		[Reactive] public string RomStatus { get; set; } = "";
		[Reactive] public bool RomStatusIsError { get; set; }
		[Reactive] public string WarningsText { get; set; } = "";
		[Reactive] public string StatusText { get; set; } = "";
		[Reactive] public double Progress { get; set; }
		[Reactive] public bool CanStart { get; set; }
		[Reactive] public bool CanStop { get; set; }
		[Reactive] public bool CanLoad { get; set; } = true;
		[Reactive] public bool ShowMovieInfo { get; set; }
		[Reactive] public int FrameOffset { get; set; }
		[Reactive] public bool IgnoreRomMismatch { get; set; }

		private bool _wasPlaying;
		private int _lastFrame;

		public TasPlayerViewModel()
		{
			Update();
		}

		public void LoadMovie(string path)
		{
			TasPlayer player = TasPlayer.Instance;
			try {
				player.Load(path, FrameOffset);
				StatusText = "";
			} catch(TasPlayerException ex) {
				StatusText = ex.Message;
			}
			Update();
		}

		/// <summary>Re-reads the movie with the current frame offset (the offset only applies when a file is loaded).</summary>
		public void ReloadMovie()
		{
			if(TasPlayer.Instance.Path != null && !TasPlayer.Instance.IsPlaying) {
				LoadMovie(TasPlayer.Instance.Path);
			}
		}

		public void Start()
		{
			try {
				TasPlayer.Instance.Start(IgnoreRomMismatch);
				StatusText = "";
			} catch(TasPlayerException ex) {
				StatusText = ex.Message;
			} catch(Exception ex) {
				TasPlayer.Instance.Stop();
				StatusText = "Playback failed: " + ex.Message;
			}
			Update();
		}

		public void Stop()
		{
			TasPlayer.Instance.Stop();
			Update();
		}

		/// <summary>Refreshes everything from the player; called by the window timer.</summary>
		public void Update()
		{
			TasPlayer player = TasPlayer.Instance;
			TasPlayerStatus status = player.Poll();

			MoviePath = player.Path ?? "";
			ShowMovieInfo = player.IsLoaded;
			CanLoad = !status.Playing;
			CanStop = status.Playing;

			if(player.IsLoaded) {
				GameName = player.GameName;
				Author = player.Author;
				TimeSpan duration = player.Duration;
				Length = $"{player.FrameCount:N0} frames ({(int)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2})";
				Rerecords = player.RerecordCount.ToString("N0");
				WarningsText = string.Join(Environment.NewLine, player.Warnings);

				string? romProblem = player.CheckRom();
				RomStatusIsError = romProblem != null;
				RomStatus = romProblem ?? "OK: the loaded ROM matches the movie.";
				CanStart = !status.Playing && (romProblem == null || (IgnoreRomMismatch && EmuApi.IsRunning()));
			} else {
				CanStart = false;
				RomStatus = "";
				RomStatusIsError = false;
				WarningsText = "";
			}

			if(status.Playing) {
				_wasPlaying = true;
				_lastFrame = status.Frame;
				Progress = status.TotalFrames > 0 ? 100.0 * status.Frame / status.TotalFrames : 0;
				StatusText = $"Playing: frame {status.Frame:N0} / {status.TotalFrames:N0}   lag frames: {status.LagFrames:N0}";
			} else if(_wasPlaying) {
				//The playback ended since the last update (Stop, the end of the movie, or the game was closed)
				_wasPlaying = false;
				if(status.Finished) {
					Progress = 100;
					StatusText = $"The movie finished after {status.TotalFrames:N0} frames. The controllers are yours again.";
				} else {
					StatusText = $"Stopped at frame {_lastFrame:N0}. The controllers are yours again.";
				}
			}
		}
	}
}
