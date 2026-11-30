using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using SabhaMujic.Desktop.ViewModels.Infrastructure;

namespace SabhaMujic.Desktop.Controls;

/// <summary>
/// Turns a TextBox into an autosaving field: <c>&lt;TextBox c:AutosaveBox.Field="{Binding NameField}" /&gt;</c> binds the
/// text to <see cref="AutosaveField.Text"/> (saved after a pause in typing), and Enter or leaving the box saves now, Esc
/// goes back to the saved value. Works with recycled list rows: the handlers always use the box's current field.
/// </summary>
public static class AutosaveBox
{
    public static readonly DependencyProperty FieldProperty = DependencyProperty.RegisterAttached(
        "Field", typeof(AutosaveField), typeof(AutosaveBox), new PropertyMetadata(null, OnFieldChanged));

    private static readonly DependencyProperty HookedProperty = DependencyProperty.RegisterAttached(
        "Hooked", typeof(bool), typeof(AutosaveBox), new PropertyMetadata(false));

    public static AutosaveField? GetField(DependencyObject element) => (AutosaveField?)element?.GetValue(FieldProperty);

    public static void SetField(DependencyObject element, AutosaveField? value) => element?.SetValue(FieldProperty, value);

    private static void OnFieldChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box)
        {
            return;
        }

        if (e.NewValue is AutosaveField field)
        {
            BindingOperations.SetBinding(box, TextBox.TextProperty, new Binding(nameof(AutosaveField.Text))
            {
                Source = field,
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
            });
        }
        else
        {
            BindingOperations.ClearBinding(box, TextBox.TextProperty);
        }

        if (!(bool)box.GetValue(HookedProperty))
        {
            box.SetValue(HookedProperty, true);
            box.PreviewKeyDown += OnPreviewKeyDown;
            box.LostKeyboardFocus += (_, _) => GetField(box)?.Commit();
        }
    }

    private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || GetField(box) is not { } field)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            field.Commit();
            box.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && field.IsDirty)
        {
            field.Revert();
            box.SelectAll();
            e.Handled = true; // only when there was something to undo, so Esc still reaches the page otherwise
        }
    }
}
