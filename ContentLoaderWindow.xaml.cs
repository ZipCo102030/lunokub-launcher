using System.Windows;

namespace Lunokub;

public partial class ContentLoaderWindow : Window
{
    internal ContentLoaderWindow(ModLoader[] loaders, bool shaders)
    {
        InitializeComponent();
        Options.ItemsSource = loaders;
        Options.SelectedIndex = 0;
        Hint.Text = shaders ? "Для шейдеров Lunokub добавит Iris и его зависимости. Выбранный загрузчик установится при первом запуске."
            : "Выбранный загрузчик установится при первом запуске. Каталог покажет совместимые моды.";
    }

    internal ModLoader? Loader => Options.SelectedItem as ModLoader?;
    private void Accept(object sender, RoutedEventArgs e) => DialogResult = true;
}
