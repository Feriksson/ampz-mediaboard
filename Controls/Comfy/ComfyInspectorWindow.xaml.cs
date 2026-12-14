using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AmpzMediaBoard.Media.Comfy;

namespace AmpzMediaBoard.Controls.Comfy;

/// <summary>
/// El explorador de metadata de ComfyUI, NO modal. El code-behind maneja las teclas (Ctrl+F, F3, Enter,
/// Esc), la selección del árbol y traer una coincidencia a la vista en el árbol virtualizado.
///
/// Uno por archivo: abrirlo de nuevo para la misma media trae al frente el que ya estaba (dos ventanas
/// iguales solo confunden). Lo abre el ⓘ de la cabecera del sector (SectorView).
/// </summary>
public partial class ComfyInspectorWindow : Window
{
    private static readonly Dictionary<string, ComfyInspectorWindow> Open = new(StringComparer.OrdinalIgnoreCase);

    private readonly ComfyInspectorViewModel _viewModel;
    private readonly string _key;

    private ComfyInspectorWindow(ComfyInspectorViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        _key = viewModel.FilePath;
        viewModel.RevealRequested += (_, node) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Reveal(node));
        Loaded += (_, _) => SearchBox.Focus();
        // ⚠ Se descuelga del evento estático de los campos fijados: si no, cada explorador cerrado
        // quedaría vivo para siempre colgado de ComfyFieldPicks.Changed.
        Closed += (_, _) =>
        {
            _viewModel.Detach();
            Open.Remove(_key);
        };
    }

    /// <summary>Abre (o trae al frente) el explorador de <paramref name="filePath"/>.</summary>
    public static void ShowFor(Window? owner, string filePath, ComfyMetadata metadata)
    {
        if (Open.TryGetValue(filePath, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new ComfyInspectorWindow(new ComfyInspectorViewModel(filePath, metadata, TrySetClipboard));
        if (owner is { IsVisible: true }) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Open[filePath] = window;
        window.Show();
        DiagLog.Write($"comfy inspector {Path.GetFileName(filePath)}");
    }

    /// <summary>
    /// ⚠ <c>SetDataObject(..., copy: true)</c>, como copiar el path: lo copiado sobrevive al cierre de la
    /// app. El portapapeles es de un solo dueño a la vez: ocupado = false (mensaje), nunca una excepción.
    /// </summary>
    private static bool TrySetClipboard(string text)
    {
        try
        {
            Clipboard.SetDataObject(text, copy: true);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        if (e.Key == Key.F && modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.F3 && modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            Step(previous: modifiers == ModifierKeys.Shift);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && modifiers == ModifierKeys.None)
        {
            // Esc limpia la búsqueda primero; recién con la búsqueda vacía cierra la ventana.
            if (!_viewModel.ClearSearch()) Close();
            e.Handled = true;
        }
    }

    private void OnSearchBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            Step(previous: Keyboard.Modifiers == ModifierKeys.Shift);
            e.Handled = true;
        }
    }

    private void Step(bool previous)
    {
        var command = previous ? _viewModel.PreviousMatchCommand : _viewModel.NextMatchCommand;
        if (command.CanExecute(null)) command.Execute(null);
    }

    private void OnTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        _viewModel.SelectedNode = e.NewValue as JsonTreeNode;

    // Baja desde el primer nivel hasta el nodo, realizando cada contenedor en el camino (el árbol está
    // virtualizado: una rama colapsada o fuera de la vista no tiene contenedores todavía), y lo selecciona.
    // La caja de búsqueda conserva el foco, así Enter sigue avanzando.
    private void Reveal(JsonTreeNode node)
    {
        var path = node.Ancestors().Where(ancestor => ancestor.Parent is not null).Reverse().Append(node);
        ItemsControl parent = Tree;
        TreeViewItem? container = null;
        foreach (var item in path)
        {
            container = ContainerFor(parent, item);
            if (container is null)
            {
                node.IsSelected = true;
                return;
            }

            if (item != node) container.IsExpanded = true;
            parent = container;
        }

        if (container is null) return;
        container.IsSelected = true;
        container.BringIntoView();
    }

    private static TreeViewItem? ContainerFor(ItemsControl parent, object item)
    {
        if (parent.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem ready) return ready;

        parent.ApplyTemplate();
        FindDescendant<ItemsPresenter>(parent)?.ApplyTemplate();
        parent.UpdateLayout();
        if (parent.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem laidOut) return laidOut;

        var index = parent.Items.IndexOf(item);
        if (index < 0 || FindDescendant<VirtualizingStackPanel>(parent) is not { } panel) return null;

        panel.BringIndexIntoViewPublic(index);
        parent.UpdateLayout();
        return parent.ItemContainerGenerator.ContainerFromIndex(index) as TreeViewItem;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(current); i++)
            {
                var child = VisualTreeHelper.GetChild(current, i);
                if (child is T match) return match;
                queue.Enqueue(child);
            }
        }
        return null;
    }
}
