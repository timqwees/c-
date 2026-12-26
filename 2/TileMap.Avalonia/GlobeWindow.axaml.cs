using Avalonia.Controls;
using System;

namespace TileMapAvalonia;

public partial class GlobeWindow : Window
{
    private readonly Uri _url;

    public GlobeWindow(string url)
    {
        _url = new Uri(url);
        InitializeComponent();
        Opened += (_, _) => GlobeWebView.Url = _url;
    }
}
