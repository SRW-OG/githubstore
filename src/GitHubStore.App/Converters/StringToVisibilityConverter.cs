using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace GitHubStore.App.Converters;

/// <summary>非空字符串显示，空/纯空白字符串折叠，避免状态或错误占位留出空白行。</summary>
public sealed class StringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
