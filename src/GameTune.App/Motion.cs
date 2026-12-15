using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace GameTune.App;

/// <summary>
/// Анимации интерфейса. Все подчиняются настройке «Анимации» (и системной настройке Windows):
/// если они выключены, элементы сразу оказываются в конечном состоянии.
/// </summary>
public static class Motion
{
    private static readonly IEasingFunction Out = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction Spring = Freeze(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 });
    private static readonly IEasingFunction InOut = Freeze(new SineEase { EasingMode = EasingMode.EaseInOut });
    private static DateTime _pageShown = DateTime.MinValue;
    private static object? _lastToggled;
    private static DateTime _lastToggledAt = DateTime.MinValue;
    private static int _stagger;

    /// <summary>Включены ли анимации. Обновляется окном из настроек.</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>Новая страница: карточки на ней появятся каскадом. Повторные перерисовки без анимации.</summary>
    public static void PageShown()
    {
        _pageShown = DateTime.UtcNow;
        _stagger = 0;
    }

    // ───────────── Наведение и нажатие: лёгкое увеличение и «пружинка» ─────────────

    public static readonly DependencyProperty HoverProperty = DependencyProperty.RegisterAttached(
        "Hover", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnHoverChanged));
    public static bool GetHover(DependencyObject element) => (bool)element.GetValue(HoverProperty);
    public static void SetHover(DependencyObject element, bool value) => element.SetValue(HoverProperty, value);

    public static readonly DependencyProperty HoverScaleProperty = DependencyProperty.RegisterAttached(
        "HoverScale", typeof(double), typeof(Motion), new PropertyMetadata(1.025));
    public static double GetHoverScale(DependencyObject element) => (double)element.GetValue(HoverScaleProperty);
    public static void SetHoverScale(DependencyObject element, double value) => element.SetValue(HoverScaleProperty, value);

    private static void OnHoverChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element || e.NewValue is not true)
            return;
        element.MouseEnter += (_, _) => ScaleTo(element, GetHoverScale(element), 160, Out);
        element.MouseLeave += (_, _) => ScaleTo(element, 1, 220, Out);
        element.PreviewMouseLeftButtonDown += (_, _) => ScaleTo(element, 0.96, 90, Out);
        element.PreviewMouseLeftButtonUp += (_, _) => ScaleTo(element, element.IsMouseOver ? GetHoverScale(element) : 1, 320, Spring);
    }

    private static void ScaleTo(UIElement element, double scale, int ms, IEasingFunction ease)
    {
        if (element is UIElement { IsEnabled: false } && scale > 1)
            return;
        var transform = Scale(element);
        if (!Enabled)
        {
            transform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            transform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            transform.ScaleX = transform.ScaleY = 1;
            return;
        }
        var animation = new DoubleAnimation(scale, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease };
        transform.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        transform.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }

    // ───────────── Появление карточек каскадом ─────────────

    public static readonly DependencyProperty AppearProperty = DependencyProperty.RegisterAttached(
        "Appear", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnAppearChanged));
    public static bool GetAppear(DependencyObject element) => (bool)element.GetValue(AppearProperty);
    public static void SetAppear(DependencyObject element, bool value) => element.SetValue(AppearProperty, value);

    private static void OnAppearChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement element && e.NewValue is true)
            element.Loaded += (_, _) => Appear(element);
    }

    private static void Appear(FrameworkElement element)
    {
        // Только в первые полсекунды после открытия страницы — иначе карточки мигали бы при каждом обновлении данных.
        if (!Enabled || DateTime.UtcNow - _pageShown > TimeSpan.FromMilliseconds(500))
            return;
        var delay = TimeSpan.FromMilliseconds(Math.Min(_stagger++ * 28, 380));
        var duration = TimeSpan.FromMilliseconds(320);
        // Пока ждёт своей очереди, карточка невидима; после анимации прозрачность возвращается к обычной.
        element.Opacity = 0;
        var fade = new DoubleAnimation(0, 1, duration) { BeginTime = delay, EasingFunction = Out };
        fade.Completed += (_, _) =>
        {
            element.Opacity = 1;
            element.BeginAnimation(UIElement.OpacityProperty, null);
        };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        var move = Translate(element);
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, duration) { BeginTime = delay, EasingFunction = Out });
    }

    // ───────────── Пункты меню: сдвиг вправо при наведении ─────────────

    public static readonly DependencyProperty NudgeProperty = DependencyProperty.RegisterAttached(
        "Nudge", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnNudgeChanged));
    public static bool GetNudge(DependencyObject element) => (bool)element.GetValue(NudgeProperty);
    public static void SetNudge(DependencyObject element, bool value) => element.SetValue(NudgeProperty, value);

    private static void OnNudgeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element || e.NewValue is not true)
            return;
        element.MouseEnter += (_, _) => Shift(element, 4);
        element.MouseLeave += (_, _) => Shift(element, 0);
    }

    private static void Shift(UIElement element, double x)
    {
        var move = Translate(element);
        if (!Enabled)
        {
            move.BeginAnimation(TranslateTransform.XProperty, null);
            move.X = 0;
            return;
        }
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, TimeSpan.FromMilliseconds(180)) { EasingFunction = Out });
    }

    // ───────────── Переключатель: кружок переезжает плавно ─────────────

    public static readonly DependencyProperty SwitchProperty = DependencyProperty.RegisterAttached(
        "Switch", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnSwitchChanged));
    public static bool GetSwitch(DependencyObject element) => (bool)element.GetValue(SwitchProperty);
    public static void SetSwitch(DependencyObject element, bool value) => element.SetValue(SwitchProperty, value);

    private static void OnSwitchChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ToggleButton toggle || e.NewValue is not true)
            return;
        toggle.Checked += (_, _) => Toggled(toggle, -18);
        toggle.Unchecked += (_, _) => Toggled(toggle, 18);
        // Списки (твики, автозагрузка, очистка) после щелчка перестраиваются, и переключатель создаётся заново.
        // Новый переключатель того же пункта доигрывает движение, чтобы анимация не обрывалась.
        toggle.Loaded += (_, _) =>
        {
            if (toggle.CommandParameter is { } key && Equals(key, _lastToggled) && DateTime.UtcNow - _lastToggledAt < TimeSpan.FromMilliseconds(600))
                Slide(toggle, toggle.IsChecked == true ? -18 : 18);
        };
    }

    private static void Toggled(ToggleButton toggle, double from)
    {
        if (!toggle.IsLoaded)
            return;
        _lastToggled = toggle.CommandParameter;
        _lastToggledAt = DateTime.UtcNow;
        Slide(toggle, from);
    }

    /// <summary>Положение кружка меняет шаблон мгновенно; здесь он «доезжает» от старого места к новому.</summary>
    private static void Slide(ToggleButton toggle, double from)
    {
        if (!Enabled || !toggle.IsLoaded || toggle.Template?.FindName("Knob", toggle) is not FrameworkElement knob)
            return;
        var move = Translate(knob);
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = Spring });
        var scale = Scale(knob);
        var squash = new DoubleAnimation(1.25, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = Out };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, squash);
    }

    // ───────────── Главная кнопка: вращающееся кольцо, волна и свечение ─────────────

    public static readonly DependencyProperty HeroProperty = DependencyProperty.RegisterAttached(
        "Hero", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnHeroChanged));
    public static bool GetHero(DependencyObject element) => (bool)element.GetValue(HeroProperty);
    public static void SetHero(DependencyObject element, bool value) => element.SetValue(HeroProperty, value);

    private static void OnHeroChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Control button || e.NewValue is not true)
            return;
        button.Loaded += (_, _) => StartHero(button);
        button.Unloaded += (_, _) => StopHero(button);
        button.MouseEnter += (_, _) => Glow(button, 34, 0.75);
        button.MouseLeave += (_, _) => Glow(button, 14, 0.35);
    }

    private static void StartHero(Control button)
    {
        if (button.Template is not { } template)
            return;
        if (template.FindName("Spin", button) is FrameworkElement spin)
        {
            var rotate = new RotateTransform();
            spin.RenderTransformOrigin = new Point(0.5, 0.5);
            spin.RenderTransform = rotate;
            spin.Opacity = Enabled ? 1 : 0.6;
            if (Enabled)
                rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(16)) { RepeatBehavior = RepeatBehavior.Forever });
        }
        if (template.FindName("Pulse", button) is FrameworkElement pulse)
        {
            var scale = new ScaleTransform(1, 1);
            pulse.RenderTransformOrigin = new Point(0.5, 0.5);
            pulse.RenderTransform = scale;
            if (Enabled)
            {
                var cycle = TimeSpan.FromSeconds(2.6);
                var growLoop = new DoubleAnimationUsingKeyFrames { Duration = cycle, RepeatBehavior = RepeatBehavior.Forever };
                growLoop.KeyFrames.Add(new EasingDoubleKeyFrame(0.96, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                growLoop.KeyFrames.Add(new EasingDoubleKeyFrame(1.16, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.8)), Out));
                growLoop.KeyFrames.Add(new DiscreteDoubleKeyFrame(1.16, KeyTime.FromTimeSpan(cycle)));
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, growLoop);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, growLoop);
                var fade = new DoubleAnimationUsingKeyFrames { Duration = cycle, RepeatBehavior = RepeatBehavior.Forever };
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.55, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.8)), Out));
                fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(cycle)));
                pulse.BeginAnimation(UIElement.OpacityProperty, fade);
            }
            else
            {
                pulse.Opacity = 0;
            }
        }
        if (template.FindName("Ring", button) is UIElement ring)
            ring.Effect = new DropShadowEffect { Color = Color.FromRgb(0xFF, 0x66, 0x3F), BlurRadius = 14, ShadowDepth = 0, Opacity = 0.35 };
    }

    private static void StopHero(Control button)
    {
        if (button.Template?.FindName("Spin", button) is FrameworkElement { RenderTransform: RotateTransform rotate })
            rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        if (button.Template?.FindName("Pulse", button) is FrameworkElement pulse)
            pulse.BeginAnimation(UIElement.OpacityProperty, null);
    }

    private static void Glow(Control button, double blur, double opacity)
    {
        if (button.Template?.FindName("Ring", button) is not UIElement { Effect: DropShadowEffect glow })
            return;
        if (!Enabled)
        {
            glow.BlurRadius = blur;
            glow.Opacity = opacity;
            return;
        }
        glow.BeginAnimation(DropShadowEffect.BlurRadiusProperty, new DoubleAnimation(blur, TimeSpan.FromMilliseconds(260)) { EasingFunction = Out });
        glow.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(opacity, TimeSpan.FromMilliseconds(260)) { EasingFunction = Out });
    }

    // ───────────── Медленный «дышащий» фон главной страницы ─────────────

    public static readonly DependencyProperty DriftProperty = DependencyProperty.RegisterAttached(
        "Drift", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnDriftChanged));
    public static bool GetDrift(DependencyObject element) => (bool)element.GetValue(DriftProperty);
    public static void SetDrift(DependencyObject element, bool value) => element.SetValue(DriftProperty, value);

    private static void OnDriftChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element || e.NewValue is not true)
            return;
        element.Loaded += (_, _) =>
        {
            if (!Enabled)
                return;
            var move = Translate(element);
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-26, 26, TimeSpan.FromSeconds(14))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = InOut });
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, 8, TimeSpan.FromSeconds(9))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = InOut });
            element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.38, 0.62, TimeSpan.FromSeconds(6))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = InOut });
        };
        element.Unloaded += (_, _) =>
        {
            if (element.RenderTransform is TransformGroup group)
                foreach (var t in group.Children.OfType<TranslateTransform>())
                {
                    t.BeginAnimation(TranslateTransform.XProperty, null);
                    t.BeginAnimation(TranslateTransform.YProperty, null);
                }
            element.BeginAnimation(UIElement.OpacityProperty, null);
        };
    }

    // ───────────── Переход между страницами ─────────────

    public static void PageTransition(FrameworkElement screen)
    {
        PageShown();
        if (!Enabled)
        {
            screen.BeginAnimation(UIElement.OpacityProperty, null);
            return;
        }
        var duration = TimeSpan.FromMilliseconds(260);
        screen.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = Out, FillBehavior = FillBehavior.Stop });
        Translate(screen).BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(18, 0, duration) { EasingFunction = Out });
    }

    // ───────────── Общие трансформации: масштаб и сдвиг живут вместе в одной группе ─────────────

    private static ScaleTransform Scale(UIElement element) => Part<ScaleTransform>(element);
    private static TranslateTransform Translate(UIElement element) => Part<TranslateTransform>(element);

    private static T Part<T>(UIElement element) where T : Transform, new()
    {
        if (element.RenderTransform is not TransformGroup group || group.IsFrozen)
        {
            group = new TransformGroup();
            group.Children.Add(new ScaleTransform(1, 1));
            group.Children.Add(new TranslateTransform());
            element.RenderTransform = group;
            element.RenderTransformOrigin = new Point(0.5, 0.5);
        }
        return group.Children.OfType<T>().First();
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
