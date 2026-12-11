using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Shawn.Utils.Wpf;

namespace _1RM.Service
{
    public class ThemeService
    {
        private readonly ResourceDictionary _appResourceDictionary;
        public ThemeConfig CurrentTheme;
        public Dictionary<string, ThemeConfig> Themes { get; } = new Dictionary<string, ThemeConfig>();

        public ThemeService(ResourceDictionary appResourceDictionary, ThemeConfig defaultTheme)
        {
            _appResourceDictionary = appResourceDictionary;

            // 1:1 aligned with rdpsync-android DarkColorScheme (Theme.kt)
            Themes.Add("Dark", new ThemeConfig()
            {
                ThemeName = "Dark",
                PrimaryMidColor = "#FF121B1F",
                PrimaryLightColor = "#FF1C282D",
                PrimaryDarkColor = "#FF172226",
                PrimaryTextColor = "#FFE1E9EC",
                AccentMidColor = "#FF7DDBC9",
                AccentLightColor = "#FFA4F2E2",
                AccentDarkColor = "#FF005044",
                AccentTextColor = "#FF00382F",
                BackgroundColor = "#FF0E1518",
                BackgroundTextColor = "#FFE1E9EC",
            });

            // 1:1 aligned with rdpsync-android LightColorScheme (Theme.kt)
            Themes.Add("Light", new ThemeConfig()
            {
                ThemeName = "Light",
                PrimaryMidColor = "#FFFAFCFD",
                PrimaryLightColor = "#FFEDF3F5",
                PrimaryDarkColor = "#FFE2ECEF",
                PrimaryTextColor = "#FF14252B",
                AccentMidColor = "#FF006B5B",
                AccentLightColor = "#FF008571",
                AccentDarkColor = "#FF005044",
                AccentTextColor = "#FFFFFFFF",
                BackgroundColor = "#FFF3F7F8",
                BackgroundTextColor = "#FF14252B",
            });

            Themes.Add("Forest", new ThemeConfig()
            {
                ThemeName = "Forest",
                PrimaryMidColor = "#FF253938",
                PrimaryLightColor = "#576660",
                PrimaryDarkColor = "#1D2D2C",
                PrimaryTextColor = "#FFFFFFFF",
                AccentMidColor = "#FF5FA291",
                AccentLightColor = "#91CFB9",
                AccentDarkColor = "#4C8174",
                AccentTextColor = "#FFFFFFFF",
                BackgroundColor = "#FFF5F5F5",
                BackgroundTextColor = "#FF303030",
            });

            CurrentTheme = defaultTheme;
            ApplyTheme(defaultTheme);
        }

        public bool IsDarkTheme
        {
            get
            {
                var bg = ColorAndBrushHelper.HexColorToMediaColor(CurrentTheme.BackgroundColor);
                double lum = (0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B) / 255.0;
                return lum < 0.5;
            }
        }

        public void ApplyTheme(ThemeConfig theme)
        {
            CurrentTheme = theme;
            const string resourceTypeKey = "__Resource_Type_Key";
            const string resourceTypeValue = "__Resource_Type_Value=theme";
            static void SetKey(IDictionary rd, string key, object value)
            {
                if (!rd.Contains(key))
                    rd.Add(key, value);
                else
                    rd[key] = value;
            }

            static SolidColorBrush FrozenBrush(string hex)
            {
                var c = ColorAndBrushHelper.HexColorToMediaColor(hex);
                var b = new SolidColorBrush(c);
                b.Freeze();
                return b;
            }

            var bgColor = ColorAndBrushHelper.HexColorToMediaColor(theme.BackgroundColor);
            bool isDark = ((0.299 * bgColor.R + 0.587 * bgColor.G + 0.114 * bgColor.B) / 255.0) < 0.5;

            var rd = new ResourceDictionary();
            SetKey(rd, resourceTypeKey, resourceTypeValue);
            SetKey(rd, "PrimaryMidColor", ColorAndBrushHelper.HexColorToMediaColor(theme.PrimaryMidColor));
            SetKey(rd, "PrimaryLightColor", ColorAndBrushHelper.HexColorToMediaColor(theme.PrimaryLightColor));
            SetKey(rd, "PrimaryDarkColor", ColorAndBrushHelper.HexColorToMediaColor(theme.PrimaryDarkColor));
            SetKey(rd, "PrimaryTextColor", ColorAndBrushHelper.HexColorToMediaColor(theme.PrimaryTextColor));
            SetKey(rd, "AccentMidColor", ColorAndBrushHelper.HexColorToMediaColor(theme.AccentMidColor));
            SetKey(rd, "AccentLightColor", ColorAndBrushHelper.HexColorToMediaColor(theme.AccentLightColor));
            SetKey(rd, "AccentDarkColor", ColorAndBrushHelper.HexColorToMediaColor(theme.AccentDarkColor));
            SetKey(rd, "AccentTextColor", ColorAndBrushHelper.HexColorToMediaColor(theme.AccentTextColor));
            SetKey(rd, "BackgroundColor", bgColor);
            SetKey(rd, "BackgroundTextColor", ColorAndBrushHelper.HexColorToMediaColor(theme.BackgroundTextColor));

            SetKey(rd, "PrimaryMidBrush", ColorAndBrushHelper.ColorToMediaBrush(theme.PrimaryMidColor));
            SetKey(rd, "PrimaryLightBrush", ColorAndBrushHelper.ColorToMediaBrush(theme.PrimaryLightColor));
            SetKey(rd, "PrimaryDarkBrush", ColorAndBrushHelper.ColorToMediaBrush(theme.PrimaryDarkColor));
            SetKey(rd, "PrimaryTextBrush", ColorAndBrushHelper.ColorToMediaBrush(theme.PrimaryTextColor));
            SetKey(rd, "AccentMidBrush", ColorAndBrushHelper.ColorToMediaBrush(theme.AccentMidColor));
            SetKey(rd, "AccentLightBrush", ColorAndBrushHelper.ColorToMediaBrush(theme.AccentLightColor));
            SetKey(rd, "AccentDarkBrush", ColorAndBrushHelper.ColorToMediaBrush(theme.AccentDarkColor));
            SetKey(rd, "AccentTextBrush", ColorAndBrushHelper.ColorToMediaBrush(theme.AccentTextColor));
            SetKey(rd, "BackgroundBrush", ColorAndBrushHelper.ColorToMediaBrush(theme.BackgroundColor));
            SetKey(rd, "BackgroundTextBrush", ColorAndBrushHelper.ColorToMediaBrush(theme.BackgroundTextColor));

            SetKey(rd, "PrimaryColor", ColorAndBrushHelper.HexColorToMediaColor(theme.AccentMidColor));
            SetKey(rd, "DarkPrimaryColor", ColorAndBrushHelper.HexColorToMediaColor(theme.AccentDarkColor));

            // Semantic RdpSync Android-aligned Material-3 tokens (Theme.kt)
            if (isDark)
            {
                SetKey(rd, "RsBackgroundBrush", FrozenBrush("#FF0E1518"));
                SetKey(rd, "RsTopBarBrush", FrozenBrush("#FF121B1F"));
                SetKey(rd, "RsCardBrush", FrozenBrush("#FF172226"));
                SetKey(rd, "RsCardHoverBrush", FrozenBrush("#FF1C282D"));
                SetKey(rd, "RsSurfaceHighBrush", FrozenBrush("#FF263338"));
                SetKey(rd, "RsPrimaryBrush", FrozenBrush("#FF7DDBC9"));
                SetKey(rd, "RsOnPrimaryBrush", FrozenBrush("#FF00382F"));
                SetKey(rd, "RsPrimaryContainerBrush", FrozenBrush("#FF005044"));
                SetKey(rd, "RsOnPrimaryContainerBrush", FrozenBrush("#FFA4F2E2"));
                SetKey(rd, "RsTextPrimaryBrush", FrozenBrush("#FFE1E9EC"));
                SetKey(rd, "RsTextSecondaryBrush", FrozenBrush("#FFB9C9CE"));
                SetKey(rd, "RsBorderBrush", FrozenBrush("#8C405359"));
                SetKey(rd, "RsReorderBorderBrush", FrozenBrush("#A67DDBC9"));
                SetKey(rd, "RsErrorContainerBrush", FrozenBrush("#FF93000A"));
                SetKey(rd, "RsOnErrorContainerBrush", FrozenBrush("#FFFFDAD6"));
                SetKey(rd, "RsOverlayScrimBrush", FrozenBrush("#A6060B0D"));
            }
            else
            {
                SetKey(rd, "RsBackgroundBrush", FrozenBrush("#FFF3F7F8"));
                SetKey(rd, "RsTopBarBrush", FrozenBrush("#FFFAFCFD"));
                SetKey(rd, "RsCardBrush", FrozenBrush("#FFFFFFFF"));
                SetKey(rd, "RsCardHoverBrush", FrozenBrush("#FFEDF3F5"));
                SetKey(rd, "RsSurfaceHighBrush", FrozenBrush("#FFE1EAED"));
                SetKey(rd, "RsPrimaryBrush", FrozenBrush("#FF006B5B"));
                SetKey(rd, "RsOnPrimaryBrush", FrozenBrush("#FFFFFFFF"));
                SetKey(rd, "RsPrimaryContainerBrush", FrozenBrush("#FFB0F2E2"));
                SetKey(rd, "RsOnPrimaryContainerBrush", FrozenBrush("#FF002F27"));
                SetKey(rd, "RsTextPrimaryBrush", FrozenBrush("#FF14252B"));
                SetKey(rd, "RsTextSecondaryBrush", FrozenBrush("#FF40575F"));
                SetKey(rd, "RsBorderBrush", FrozenBrush("#99B9CDD2"));
                SetKey(rd, "RsReorderBorderBrush", FrozenBrush("#A6006B5B"));
                SetKey(rd, "RsErrorContainerBrush", FrozenBrush("#FFFFDAD6"));
                SetKey(rd, "RsOnErrorContainerBrush", FrozenBrush("#FF410002"));
                SetKey(rd, "RsOverlayScrimBrush", FrozenBrush("#730A1418"));
            }

            var font = GetFontFamily(theme.FontFamily);
            SetKey(rd, "GlobalFontFamily", font);
            theme.FontSize = Math.Max(10, theme.FontSize);
            double globalFontSizeSmall = Math.Min(20.0, theme.FontSize - 2.0);
            double globalFontSizeBody = Math.Min(20.0, theme.FontSize);
            double globalFontSizeSubtitle = Math.Min(20.0, theme.FontSize + 2.0);
            double globalFontSizeTitle = Math.Min(20.0, theme.FontSize + 6.0);
            SetKey(rd, "GlobalFontSizeTitle", globalFontSizeTitle);
            SetKey(rd, "GlobalFontSizeSubtitle", globalFontSizeSubtitle);
            SetKey(rd, "GlobalFontSizeBody", globalFontSizeBody);
            SetKey(rd, "GlobalFontSizeSmall", globalFontSizeSmall);

            var rs = _appResourceDictionary.MergedDictionaries.Where(o =>
                (o?.Source?.IsAbsoluteUri == true && o.Source.AbsolutePath.ToLower().IndexOf("Default.xaml", StringComparison.OrdinalIgnoreCase) >= 0)
                || o?[resourceTypeKey]?.ToString() == resourceTypeValue).ToArray();
            foreach (var r in rs)
            {
                _appResourceDictionary.MergedDictionaries.Remove(r);
            }

            _appResourceDictionary.MergedDictionaries.Add(rd);
        }

        private static FontFamily GetFontFamily(string name)
        {
            var fontFamily = Fonts.SystemFontFamilies.FirstOrDefault(x => string.Equals(x.Source, name, StringComparison.CurrentCultureIgnoreCase));
            fontFamily ??= Fonts.SystemFontFamilies.FirstOrDefault(x => string.Equals(x.Source, "Microsoft YaHei UI", StringComparison.CurrentCultureIgnoreCase));
            fontFamily ??= Fonts.SystemFontFamilies.FirstOrDefault(x => string.Equals(x.Source, "Microsoft YaHei", StringComparison.CurrentCultureIgnoreCase));
            fontFamily ??= Fonts.SystemFontFamilies.FirstOrDefault(x => x.Source.EndsWith("YaHei", StringComparison.OrdinalIgnoreCase));
            fontFamily ??= Fonts.SystemFontFamilies.FirstOrDefault(x => x.Source.IndexOf("YaHei", StringComparison.OrdinalIgnoreCase) >= 0);
            fontFamily ??= Fonts.SystemFontFamilies.FirstOrDefault(x => x.Source.IndexOf("雅黑", StringComparison.OrdinalIgnoreCase) >= 0);
            return fontFamily ?? Fonts.SystemFontFamilies.First();
        }
    }
}
