using System.Globalization;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using StalkerModLauncher.Models;

namespace StalkerModLauncher.Infrastructure;

public sealed class ProfileBadgeImageConverter : IValueConverter
{
    private const int BadgeDecodePixelWidth = 64;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ProfileBadge, BitmapImage> Images = new();

    internal static BitmapImage? GetImage(ProfileBadge badge)
    {
        if (badge == ProfileBadge.Default)
        {
            return null;
        }

        return Images.GetOrAdd(badge, static key =>
        {
            var fileName = key.ToString().ToLowerInvariant();
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = BadgeDecodePixelWidth;
            image.UriSource = new Uri($"pack://application:,,,/CORDON;component/Resources/ProfileBadges/{fileName}.png");
            image.EndInit();
            image.Freeze();
            return image;
        });
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is ProfileBadge badge ? GetImage(badge) : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
