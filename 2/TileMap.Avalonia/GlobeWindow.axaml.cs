using System;
using Avalonia.Controls;

namespace TileMapAvalonia;

public partial class GlobeWindow : Window
{
    private readonly Uri _url;

    public GlobeWindow(string url)
    {
        _url = new Uri(url);
        InitializeComponent();
        GlobeWebView.Url = _url;
    }
}
