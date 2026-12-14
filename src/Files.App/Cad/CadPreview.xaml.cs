// Consysto fork: CAD preview for the info pane.

using Consysto.CadPreview.WinUI;
using Consysto.CadPreview.Annotations;
using Files.App.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Extensions.Logging;

namespace Files.App.Cad
{
	public sealed partial class CadPreview : UserControl
	{
		public CadPreview(CadPreviewViewModel model)
		{
			ViewModel = model;
			InitializeComponent();

			// Geometry gets an interactive view; files we cannot draw (DWG solids, Inventor, sliced 3MF) show their embedded image.
			if (model.Drawing is not null)
			{
				var drawingView = new CadDrawingView { Drawing = model.Drawing, MeasureText = MeasureText() };
				drawingView.AnnotationsChanged += DrawingView_AnnotationsChanged;
				Host.Children.Add(drawingView);
				_ = LoadAnnotationsAsync(drawingView);
			}
			else if (model.Mesh is not null)
				ShowMesh(model.Mesh);

			model.PropertyChanged += ViewModel_PropertyChanged;
			Unloaded += CadPreview_Unloaded;
		}

		/// <summary>Where the same details are listed beside the preview, as in the info pane, they are not repeated under it.</summary>
		public void HideProperties()
		{
			PropertiesList.Visibility = Visibility.Collapsed;
		}

		private async Task LoadAnnotationsAsync(CadDrawingView drawingView)
		{
			try
			{
				var path = ViewModel.Item.ItemPath;
				if (string.IsNullOrWhiteSpace(path))
					return;
				var document = await DimensionAnnotationStore.LoadAsync(path);
				drawingView.AnnotationDocument = document;
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "Could not load saved CAD dimensions for {Path}", ViewModel.Item.ItemPath);
			}
		}

		private async void DrawingView_AnnotationsChanged(DimensionAnnotationDocument document)
		{
			try
			{
				var path = ViewModel.Item.ItemPath;
				if (string.IsNullOrWhiteSpace(path))
					return;
				var fullPath = SystemIO.Path.GetFullPath(path);
				await DimensionAnnotationStore.SaveAsync(fullPath, document with { SourceIdentity = fullPath });
				var thumbnail = await CadThumbnailService.GetThumbnailAsync(fullPath, 256);
				if (thumbnail is not null)
					ViewModel.Item.FileImage = await thumbnail.ToBitmapAsync(256);
			}
			catch (Exception ex)
			{
				App.Logger.LogError(ex, "Could not save CAD dimensions for {Path}", ViewModel.Item.ItemPath);
			}
		}

		private void ShowMesh(Consysto.CadPreview.Mesh.Mesh3D mesh)
		{
			StoredPicture.Visibility = Visibility.Collapsed;
			var meshView = new CadMeshView { Mesh = mesh, MeasureText = MeasureText() };
			meshView.AnnotationsChanged += MeshView_AnnotationsChanged;
			Host.Children.Add(meshView);
			_ = LoadMeshAnnotationsAsync(meshView);
		}

		private async Task LoadMeshAnnotationsAsync(CadMeshView meshView)
		{
			try
			{
				var path = ViewModel.Item.ItemPath;
				if (!string.IsNullOrWhiteSpace(path))
					meshView.AnnotationDocument = await DimensionAnnotationStore.LoadAsync(path);
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "Could not load saved 3D CAD dimensions for {Path}", ViewModel.Item.ItemPath);
			}
		}

		private async void MeshView_AnnotationsChanged(DimensionAnnotationDocument document)
		{
			try
			{
				var path = ViewModel.Item.ItemPath;
				if (string.IsNullOrWhiteSpace(path))
					return;
				var fullPath = SystemIO.Path.GetFullPath(path);
				await DimensionAnnotationStore.SaveAsync(fullPath, document with { SourceIdentity = fullPath });
			}
			catch (Exception ex)
			{
				App.Logger.LogError(ex, "Could not save 3D CAD dimensions for {Path}", ViewModel.Item.ItemPath);
			}
		}

		// The saved picture was shown while the shape was built; now the shape takes its place
		private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
		{
			if (e.PropertyName == nameof(CadPreviewViewModel.Mesh) && ViewModel.Mesh is { } mesh)
				ShowMesh(mesh);
		}

		private CadPreviewViewModel ViewModel { get; }

		private static CadMeasureText MeasureText() => new()
		{
			BoundsTool = Strings.ConsystoCadMeasureBounds.GetLocalizedResource(),
			DistanceTool = Strings.ConsystoCadMeasureDistance.GetLocalizedResource(),
			RadiusTool = Strings.ConsystoCadMeasureRadius.GetLocalizedResource(),
			AngleTool = Strings.ConsystoCadMeasureAngle.GetLocalizedResource(),
			Clear = Strings.ConsystoCadMeasureClear.GetLocalizedResource(),
			Millimeters = Strings.ConsystoCadMeasureMillimeters.GetLocalizedResource(),
			BoundsFormat = Strings.ConsystoCadMeasureBoundsFormat.GetLocalizedResource(),
			DistanceFormat = Strings.ConsystoCadMeasureDistanceFormat.GetLocalizedResource(),
			CentresFormat = Strings.ConsystoCadMeasureCentresFormat.GetLocalizedResource(),
			RadiusFormat = Strings.ConsystoCadMeasureRadiusFormat.GetLocalizedResource(),
			AngleFormat = Strings.ConsystoCadMeasureAngleFormat.GetLocalizedResource(),
			DistancePrompt = Strings.ConsystoCadMeasureDistancePrompt.GetLocalizedResource(),
			RadiusPrompt = Strings.ConsystoCadMeasureRadiusPrompt.GetLocalizedResource(),
			RadiusPointsPrompt = Strings.ConsystoCadMeasureRadiusPointsPrompt.GetLocalizedResource(),
			AnglePrompt = Strings.ConsystoCadMeasureAnglePrompt.GetLocalizedResource(),
			Preparing = Strings.ConsystoCadMeasurePreparing.GetLocalizedResource(),
			MeasureFailed = Strings.ConsystoCadMeasureMeasureFailed.GetLocalizedResource(),
			UnitsAssumed = Strings.ConsystoCadMeasureUnitsAssumed.GetLocalizedResource(),
			DrawingUnits = Strings.ConsystoCadMeasureDrawingUnits.GetLocalizedResource(),
			DrawingBoundsFormat = Strings.ConsystoCadMeasureDrawingBoundsFormat.GetLocalizedResource(),
			DrawingDistanceFormat = Strings.ConsystoCadMeasureDrawingDistanceFormat.GetLocalizedResource(),
			DrawingCentresFormat = Strings.ConsystoCadMeasureDrawingCentresFormat.GetLocalizedResource(),
			DrawingDistancePrompt = Strings.ConsystoCadMeasureDrawingDistancePrompt.GetLocalizedResource(),
			DrawingRadiusPrompt = Strings.ConsystoCadMeasureDrawingRadiusPrompt.GetLocalizedResource(),
			DrawingNoArc = Strings.ConsystoCadMeasureDrawingNoArc.GetLocalizedResource(),
			DrawingAnglePrompt = Strings.ConsystoCadMeasureDrawingAnglePrompt.GetLocalizedResource(),
			DrawingUnitsUnknown = Strings.ConsystoCadMeasureDrawingUnitsUnknown.GetLocalizedResource(),
		};

		/// <summary>A part of the assembly is shown where it lies: its own folder, with the file selected.</summary>
		private void References_ItemClick(object sender, ItemClickEventArgs e)
		{
			if (e.ClickedItem is not CadReferenceRow { IsFound: true } row ||
				SystemIO.Path.GetDirectoryName(row.Path) is not { } folder)
			{
				return;
			}

			Ioc.Default.GetService<IContentPageContext>()?.ShellPage?
				.NavigateToPath(folder, new NavigationArguments() { SelectItems = [SystemIO.Path.GetFileName(row.Path)] });
		}

		private void CadPreview_Unloaded(object sender, RoutedEventArgs e)
		{
			ViewModel.PreviewControlBase_Unloaded(sender, e);
			ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
			Unloaded -= CadPreview_Unloaded;
		}
	}
}
