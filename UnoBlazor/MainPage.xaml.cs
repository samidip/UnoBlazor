using Microsoft.Web.WebView2.Core;

namespace UnoBlazor;

public sealed partial class MainPage : Page
{
    private const string LocalWebHost = "appassets.example";

    public MainPage()
    {
        this.InitializeComponent();
        MyWebView.Loaded += async (s, e) =>
        {
            await MyWebView.EnsureCoreWebView2Async();

#if __IOS__
            var baseUri = await BundleWebContentServerHost.GetBaseUriAsync();
            MyWebView.CoreWebView2.Navigate(new Uri(baseUri, "index.html").ToString());
#else
            MyWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(LocalWebHost, "WebContent", CoreWebView2HostResourceAccessKind.Allow);
            MyWebView.CoreWebView2.Navigate($"https://{LocalWebHost}/index.html");
#endif
        };
    }
}
