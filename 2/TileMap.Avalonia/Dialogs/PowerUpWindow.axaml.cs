using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TileMapAvalonia.Dialogs;

public partial class PowerUpWindow : Window
{
    private sealed record KeySpec(string Key, string Label, string Hint, bool IsSecret);

    private static readonly KeySpec[] Keys =
    {
        new("FIRMS_MAP_KEY", "NASA FIRMS — горячие точки пожаров",
            "Необязательно: глобальные термоточки VIIRS; без ключа работают периметры NIFC (США)", false),
        new("OPENSKY_CLIENT_ID", "OpenSky OAuth — client ID",
            "Необязательно: больше квоты на опрос самолётов, чем анонимно", false),
        new("OPENSKY_CLIENT_SECRET", "OpenSky OAuth — client secret",
            "Из личного кабинета OpenSky (opensky-network.org)", true),
        new("TOMTOM_API_KEY", "TomTom — пробки в реальном времени",
            "Бесплатный тариф на developer.tomtom.com", true),
        new("CESIUM_ION_TOKEN", "Cesium ion — 3D-глобус и рельеф",
            "На будущее для 3D; токен на ion.cesium.com", true),
        new("GOOGLE_MAPS_API_KEY", "Google Maps — фотореалистичный 3D",
            "На будущее для 3D-тайлов", true),
        new("MAPILLARY_CLIENT_TOKEN", "Mapillary — панорамы улиц",
            "На будущее для слоя улиц", true),
        new("AISSTREAM_API_KEY", "AISStream — корабли в реальном времени",
            "На будущее для слоя судов", true),
        new("OPENAI_API_KEY", "OpenAI — голос и чат аналитика",
            "На будущее для голосового управления", true)
    };

    private readonly Dictionary<string, TextBox> _boxes = new();

    public PowerUpWindow()
    {
        InitializeComponent();
        BuildRows();
        StatusText.Text = "Файл конфигурации: " + App.Config.EnvPath;
    }

    private void BuildRows()
    {
        foreach (KeySpec spec in Keys)
        {
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("250,*")
            };

            var label = new TextBlock
            {
                Text = spec.Label,
                Foreground = Avalonia.Media.Brushes.LightSlateGray,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            };
            label.SetValue(Grid.ColumnProperty, 0);

            var box = new TextBox
            {
                Watermark = spec.Hint,
                PasswordChar = spec.IsSecret ? '•' : '\0',
                Text = App.Config.GetLocal(spec.Key)
            };
            if (spec.IsSecret && App.Config.IsExternal(spec.Key))
            {
                box.Watermark = "Задан через переменные окружения";
            }
            box.SetValue(Grid.ColumnProperty, 1);

            grid.Children.Add(label);
            grid.Children.Add(box);
            _boxes[spec.Key] = box;
            KeyRows.Children.Add(grid);
        }
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        var updates = new Dictionary<string, string>();
        foreach (KeySpec spec in Keys)
        {
            if (!App.Config.IsExternal(spec.Key))
            {
                updates[spec.Key] = _boxes[spec.Key].Text ?? string.Empty;
            }
        }

        try
        {
            App.Config.SaveLocal(updates);
            App.ReloadConfig();
            StatusText.Text = "Сохранено в локальный .env. Слои подхватят ключи при следующем включении или в течение 60 с.";
            Close(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось сохранить .env: " + ex.Message;
        }
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);
}
