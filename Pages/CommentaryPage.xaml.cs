
using System.Windows;
using System.Windows.Threading;

using UserControl = System.Windows.Controls.UserControl;

namespace MarvinsAIRARefactored.Pages;

public partial class CommentaryPage : UserControl
{
	private readonly DispatcherTimer _refreshTimer;

	public CommentaryPage()
	{
		InitializeComponent();

		_refreshTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromMilliseconds( 333 )
		};

		_refreshTimer.Tick += RefreshTimer_Tick;

		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		RefreshStatus();

		_refreshTimer.Start();
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		_refreshTimer.Stop();
	}

	private void RefreshTimer_Tick( object? sender, EventArgs e )
	{
		RefreshStatus();
	}

	private void RefreshStatus()
	{
		var app = App.Instance;

		if ( app == null )
		{
			return;
		}

		// Commentary status

		var commentary = app.Commentary;

		if ( commentary != null )
		{
			GenerationStatus_TextBlock.Text = commentary.IsGenerationInFlight ? "In Flight" : "Idle";
			PendingCount_TextBlock.Text = commentary.PendingOpportunityCount.ToString();

			var lastSpokenUtc = commentary.LastSpokenUtc;

			if ( lastSpokenUtc.HasValue )
			{
				var elapsed = DateTime.UtcNow - lastSpokenUtc.Value;
				LastSpokenTime_TextBlock.Text = $"{lastSpokenUtc.Value.ToLocalTime():HH:mm:ss} ({elapsed.TotalSeconds:F0}s ago)";
			}
			else
			{
				LastSpokenTime_TextBlock.Text = "—";
			}

			var lastSpokenLine = commentary.LastSpokenLine;
			LastSpokenLine_TextBlock.Text = string.IsNullOrEmpty( lastSpokenLine ) ? "—" : lastSpokenLine;

			var lastGeneratedLine = commentary.LastGeneratedLine;
			LastGeneratedLine_TextBlock.Text = string.IsNullOrEmpty( lastGeneratedLine ) ? "—" : lastGeneratedLine;

			var lastSkipReason = commentary.LastSkipReason;
			LastSkipReason_TextBlock.Text = string.IsNullOrEmpty( lastSkipReason ) ? "—" : lastSkipReason;
		}

		// Broadcast focus status

		var broadcastDirector = app.BroadcastDirector;

		if ( broadcastDirector != null )
		{
			var focusTarget = broadcastDirector.GetCurrentFocusTarget();

			if ( focusTarget != null )
			{
				FocusReason_TextBlock.Text = focusTarget.Reason.ToString();
				FocusPriority_TextBlock.Text = focusTarget.Priority.ToString();
				FocusPrimaryDriver_TextBlock.Text = string.IsNullOrEmpty( focusTarget.PrimaryDriverName ) ? "—" : focusTarget.PrimaryDriverName;
				FocusSecondaryDriver_TextBlock.Text = string.IsNullOrEmpty( focusTarget.SecondaryDriverName ) ? "—" : focusTarget.SecondaryDriverName;
				FocusSummary_TextBlock.Text = string.IsNullOrEmpty( focusTarget.Summary ) ? "—" : focusTarget.Summary;
			}
			else
			{
				FocusReason_TextBlock.Text = "—";
				FocusPriority_TextBlock.Text = "—";
				FocusPrimaryDriver_TextBlock.Text = "—";
				FocusSecondaryDriver_TextBlock.Text = "—";
				FocusSummary_TextBlock.Text = "—";
			}
		}
	}
}
