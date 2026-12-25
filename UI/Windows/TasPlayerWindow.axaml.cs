using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Mesen.Config;
using Mesen.Tas;
using Mesen.Utilities;
using Mesen.ViewModels;
using System;

namespace Mesen.Windows
{
	/// <summary>Loads a BizHawk .bk2 movie and plays it from power-on in the running game.</summary>
	public class TasPlayerWindow : MesenWindow
	{
		private DispatcherTimer _timer;

		public TasPlayerWindow()
		{
			InitializeComponent();
#if DEBUG
			this.AttachDevTools();
#endif
			DataContext = new TasPlayerViewModel();

			_timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Normal, (s, e) => Model.Update());
			_timer.Start();
		}

		private TasPlayerViewModel Model => (TasPlayerViewModel)DataContext!;

		private void InitializeComponent()
		{
			AvaloniaXamlLoader.Load(this);
		}

		protected override void OnClosed(EventArgs e)
		{
			_timer.Stop();
			//The movie only drives the controllers while the player is open
			TasPlayer.Instance.Stop();
			base.OnClosed(e);
		}

		private async void Browse_OnClick(object sender, RoutedEventArgs e)
		{
			string? filename = await FileDialogHelper.OpenFile(ConfigManager.MovieFolder, this, FileDialogHelper.Bk2Ext);
			if(filename != null) {
				Model.LoadMovie(filename);
			}
		}

		private void Reload_OnClick(object sender, RoutedEventArgs e)
		{
			Model.ReloadMovie();
		}

		private void Start_OnClick(object sender, RoutedEventArgs e)
		{
			Model.Start();
		}

		private void Stop_OnClick(object sender, RoutedEventArgs e)
		{
			Model.Stop();
		}

		private void Close_OnClick(object sender, RoutedEventArgs e)
		{
			Close();
		}
	}
}
