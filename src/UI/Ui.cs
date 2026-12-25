// Base de las ventanas: carga del XAML incluido en el programa, aspecto claro u oscuro y piezas comunes.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Puente.Native;

namespace Puente.UI
{
    public static class Ui
    {
        // nombre, claro, oscuro
        static readonly string[] palette =
        {
            "Bg", "#F4F6F9", "#12161C",        "Side", "#FFFFFF", "#181D25",      "Card", "#FFFFFF", "#1E242E",
            "Hover", "#EDF1F6", "#29313D",     "Press", "#E1E7EF", "#323C4A",     "Line", "#DDE3EA", "#2D3643",
            "Field", "#FFFFFF", "#12161C",     "FieldLine", "#B9C3CF", "#465264", "Text", "#17202E", "#E9EDF3",
            "Dim", "#556172", "#9BA7B7",       "Accent", "#0F62D6", "#58A2FF",    "AccentHover", "#0B50B0", "#7AB6FF",
            "AccentText", "#FFFFFF", "#07121F", "AccentSoft", "#E3EDFC", "#1C324F", "Good", "#13784D", "#3FCB8B",
            "GoodSoft", "#E2F4EB", "#15322A",  "Warn", "#855600", "#F0B84B",      "WarnSoft", "#FCF0D6", "#352A14",
            "Bad", "#B92C25", "#FF8278",       "BadSoft", "#FBE8E6", "#3A2020",   "Video", "#0E1013", "#0E1013"
        };
        static bool loaded;
        static string mode = "auto";

        public static bool Dark { get; private set; }

        // ------------------------------------------------------------ aspecto

        /// <summary>Prepara los estilos y colores. Hay que llamarlo despues de crear la Application.</summary>
        public static void ApplyTheme(string wanted)
        {
            mode = wanted;
            ResourceDictionary r = Application.Current.Resources;
            Dark = wanted == "oscuro" || (wanted != "claro" && SystemIsDark());
            for (int i = 0; i < palette.Length; i += 3)
            {
                Color c = (Color)ColorConverter.ConvertFromString(palette[i + (Dark ? 2 : 1)]);
                if (SystemParameters.HighContrast) c = Contrast(palette[i], c);
                var b = new SolidColorBrush(c); b.Freeze();
                r[palette[i]] = b;
            }
            if (!loaded)
            {
                loaded = true;
                using (Stream s = Resource("Tema.xaml")) r.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(s));
                SystemEvents.UserPreferenceChanged += delegate { Application a = Application.Current; if (a != null) a.Dispatcher.BeginInvoke(new Action(() => ApplyTheme(mode))); };
            }
            foreach (Window w in Application.Current.Windows) Caption(w);
        }

        static Color Contrast(string name, Color normal)
        {
            switch (name)
            {
                case "Text": case "Dim": case "Line": case "FieldLine": case "Good": case "Warn": case "Bad": return SystemColors.WindowTextColor;
                case "Accent": case "AccentHover": return SystemColors.HighlightColor;
                case "AccentText": return SystemColors.HighlightTextColor;
                case "Video": return normal;
                default: return SystemColors.WindowColor;
            }
        }

        static bool SystemIsDark()
        {
            try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) return k != null && k.GetValue("AppsUseLightTheme") is int && (int)k.GetValue("AppsUseLightTheme") == 0; }
            catch (Exception) { return false; }
        }

        public static Brush Brush(string name) { return (Brush)Application.Current.Resources[name]; }

        // ------------------------------------------------------------ ventanas

        static Stream Resource(string name)
        {
            Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
            if (s == null) throw new FileNotFoundException(name);
            return s;
        }

        public static FrameworkElement Load(string xaml) { using (Stream s = Resource(xaml)) return (FrameworkElement)XamlReader.Load(s); }

        /// <summary>Carga un XAML incluido y lo pone como contenido de la ventana.</summary>
        public static FrameworkElement Fill(Window w, string xaml)
        {
            FrameworkElement root = Load(xaml);
            w.Content = root;
            Prepare(w);
            return root;
        }

        public static void Prepare(Window w)
        {
            w.SetResourceReference(Control.BackgroundProperty, "Bg");
            w.SetResourceReference(Control.ForegroundProperty, "Text");
            w.SetResourceReference(Control.FontFamilyProperty, "Body");
            w.FontSize = 14; w.UseLayoutRounding = true; w.SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(w, TextFormattingMode.Display);
            w.Icon = AppIcon();
            w.SourceInitialized += delegate { Caption(w); };
        }

        static BitmapSource icon;
        static BitmapSource AppIcon()
        {
            if (icon != null) return icon;
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("puente.ico"))
            {
                if (s == null) return null;
                var d = new IconBitmapDecoder(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                foreach (BitmapFrame f in d.Frames) if (icon == null || (f.PixelWidth <= 64 && f.PixelWidth > icon.PixelWidth)) icon = f;
                return icon;
            }
        }

        // Barra de titulo del color de la ventana (Windows 11) u oscura (Windows 10).
        static void Caption(Window w)
        {
            IntPtr h = new WindowInteropHelper(w).Handle;
            if (h == IntPtr.Zero) return;
            int dark = Dark ? 1 : 0;
            Win32.DwmSetWindowAttribute(h, 20, ref dark, 4);
            Color c = ((SolidColorBrush)Brush("Side")).Color;
            int color = c.R | c.G << 8 | c.B << 16;
            Win32.DwmSetWindowAttribute(h, 35, ref color, 4);
        }

        public static T Get<T>(this FrameworkElement root, string name) where T : class
        {
            var o = root.FindName(name) as T;
            if (o == null) throw new InvalidOperationException("Falta " + name + " en el XAML");
            return o;
        }

        public static void Show(this UIElement e, bool visible) { e.Visibility = visible ? Visibility.Visible : Visibility.Collapsed; }

        /// <summary>Ejecuta en el hilo de las ventanas sin esperar.</summary>
        public static void Post(this DispatcherObject o, Action a)
        {
            if (!o.Dispatcher.HasShutdownStarted) o.Dispatcher.BeginInvoke(DispatcherPriority.Normal, a);
        }

        /// <summary>Tipo de letra y color para lo que se abre en una ventanita aparte, que no los hereda.</summary>
        public static void Dress(FrameworkElement e)
        {
            e.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Text");
            e.SetResourceReference(System.Windows.Documents.TextElement.FontFamilyProperty, "Body");
            System.Windows.Documents.TextElement.SetFontSize(e, 14);
            e.UseLayoutRounding = true; e.SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(e, TextFormattingMode.Display);
        }

        public static void Post(this Dispatcher d, Action a)
        {
            if (!d.HasShutdownStarted) d.BeginInvoke(DispatcherPriority.Normal, a);
        }

        // ------------------------------------------------------------ piezas

        public static TextBlock Text(string text, string style)
        {
            var t = new TextBlock(); t.Text = text;
            if (style != null) t.SetResourceReference(FrameworkElement.StyleProperty, style);
            return t;
        }

        public static TextBlock Glyph(string glyph, double size, string color)
        {
            TextBlock t = Text(glyph, "Icon");
            t.FontSize = size;
            if (color != null) t.SetResourceReference(TextBlock.ForegroundProperty, color);
            return t;
        }

        public static Button IconButton(string glyph, string name)
        {
            var b = new Button(); b.Content = glyph; b.ToolTip = name;
            AutomationProperties.SetName(b, name);
            b.SetResourceReference(FrameworkElement.StyleProperty, "IconButton");
            return b;
        }

        /// <summary>Icono seguido de texto, para botones.</summary>
        public static UIElement Labeled(string glyph, string text)
        {
            var p = new StackPanel(); p.Orientation = Orientation.Horizontal;
            TextBlock g = Glyph(glyph, 15, null);
            p.Children.Add(g);
            if (!string.IsNullOrEmpty(text)) { var t = new TextBlock(); t.Text = text; t.Margin = new Thickness(8, 0, 0, 0); t.VerticalAlignment = VerticalAlignment.Center; p.Children.Add(t); }
            return p;
        }

        public static MenuItem Item(string header, string glyph, Action click)
        {
            var m = new MenuItem(); m.Header = header; m.Tag = glyph;
            if (click != null) m.Click += delegate { click(); };
            return m;
        }

        /// <summary>Abre un menu debajo de un boton.</summary>
        public static void OpenUnder(this ContextMenu m, FrameworkElement button)
        {
            m.PlacementTarget = button; m.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            m.HorizontalOffset = -8;
            m.IsOpen = true;
        }

        /// <summary>Circulo giratorio de espera.</summary>
        public static FrameworkElement Spinner(double size)
        {
            var p = new System.Windows.Shapes.Path();
            p.Data = Geometry.Parse("M 18,2 A 16,16 0 0 1 34,18"); p.StrokeThickness = 3.5; p.StrokeStartLineCap = p.StrokeEndLineCap = PenLineCap.Round;
            p.SetResourceReference(Shape.StrokeProperty, "Accent");
            var ring = new Ellipse(); ring.Width = ring.Height = 36; ring.StrokeThickness = 3.5; ring.Margin = new Thickness(0); ring.Opacity = 0.22;
            ring.SetResourceReference(Shape.StrokeProperty, "Accent");
            var g = new Grid(); g.Width = g.Height = 36; g.Children.Add(ring); g.Children.Add(p);
            var r = new RotateTransform(0, 18, 18); p.RenderTransform = r;
            g.IsVisibleChanged += delegate
            {
                r.BeginAnimation(RotateTransform.AngleProperty, g.IsVisible && SystemParameters.ClientAreaAnimation ? Spin() : null);
            };
            var v = new Viewbox(); v.Width = v.Height = size; v.Child = g;
            AutomationProperties.SetName(v, "Espera");
            return v;
        }
        static AnimationTimeline Spin()
        {
            var a = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(900)));
            a.RepeatBehavior = RepeatBehavior.Forever;
            Timeline.SetDesiredFrameRate(a, 30);
            return a;
        }

        public static void Copy(string text)
        {
            try { Clipboard.SetDataObject(text, true); }
            catch (System.Runtime.InteropServices.COMException) { } // otro programa tiene el portapapeles abierto
        }

        /// <summary>Lleva la ventana al frente aunque estuviera minimizada o detras de otras.</summary>
        public static void BringUp(this Window w)
        {
            if (!w.IsVisible) w.Show();
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
        }
    }
}
