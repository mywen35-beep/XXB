using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XXB.Desktop;
using XXB.Desktop.Views;

internal static partial class Program
{
    private static void TestFishingTutorialImage()
    {
        var app = new App();
        app.InitializeComponent();
        var tutorial = new FishingTutorialDialog();
        try
        {
            tutorial.Show();
            tutorial.UpdateLayout();

            var scrollViewer = (ScrollViewer)tutorial.Content;
            var content = scrollViewer.Content as StackPanel
                ?? throw new InvalidOperationException("The fishing tutorial content was not rendered.");
            var details = content.Children[0] as StackPanel
                ?? throw new InvalidOperationException("The fishing tutorial details were not rendered.");
            var lakeImage = FindVisual<Image>(tutorial,
                image => AutomationProperties.GetName(image) == "湖钓示意图")
                ?? throw new InvalidOperationException("The lake fishing tutorial image was not rendered.");
            var lakeDetail = FindVisual<TextBlock>(tutorial,
                text => AutomationProperties.GetName(text) ==
                    "①湖钓：需要用地面贴图在湖边画上白线，围成一个圈即可循环自动钓鱼。")
                ?? throw new InvalidOperationException("The lake fishing tutorial detail was not rendered.");
            var pixel = 1 / Math.Min(
                VisualTreeHelper.GetDpi(tutorial).DpiScaleX,
                VisualTreeHelper.GetDpi(tutorial).DpiScaleY);

            Check(content.Children.Count == 2 &&
                details.Children.Count == 5 &&
                ReferenceEquals(details.Children[0], lakeDetail) &&
                ReferenceEquals(details.Children[1], lakeImage) &&
                lakeImage.Source is BitmapSource { PixelWidth: 916, PixelHeight: 780 } &&
                lakeImage.Stretch == Stretch.Uniform &&
                lakeImage.ActualWidth > 0 &&
                lakeImage.ActualWidth <= 460 + pixel &&
                Math.Abs(lakeImage.ActualWidth * 780 / 916 - lakeImage.ActualHeight) <= pixel &&
                scrollViewer.VerticalScrollBarVisibility == ScrollBarVisibility.Auto,
                "the lake fishing tutorial image is placed below lake fishing and keeps its aspect ratio");
        }
        finally
        {
            tutorial.Close();
        }
    }
}
