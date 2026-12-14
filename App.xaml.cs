namespace ArmaDetector;

public partial class App : Application
{
	private readonly DetectorPage _detectorPage;

	public App(DetectorPage detectorPage)
	{
		InitializeComponent();
		_detectorPage = detectorPage;
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		return new Window(_detectorPage);
	}
}