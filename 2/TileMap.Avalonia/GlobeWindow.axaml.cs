using Avalonia.Controls;
using System;

namespace TileMapAvalonia;

public partial class GlobeWindow : Window
{
    public GlobeWindow(string url)
    {
        InitializeComponent();
        GlobeWebView.Url = new Uri(url);
    }
}
