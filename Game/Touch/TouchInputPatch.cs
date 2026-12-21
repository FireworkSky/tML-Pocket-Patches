using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using MobileLauncher.Bootstrap.Compatibility;
using MonoMod.RuntimeDetour;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameInput;

namespace MobileLauncher.Patches.Touch;

/// <summary>
/// Publishes the SDL gesture sample as a single game mouse, alongside the
/// independent Android hardware mouse and Terraria's controller navigation.
/// </summary>
internal static class TouchInputPatch
{
    private delegate void OnIsMouseVisibleChangedOrig(bool visible);
    private delegate void OnIsMouseVisibleChangedHook(OnIsMouseVisibleChangedOrig orig, bool visible);
    private delegate MouseState MouseGetStateOrig();
    private delegate MouseState MouseGetStateHook(MouseGetStateOrig orig);
    private delegate void DrawCursorOrig(Vector2 bonus, bool smart);
    private delegate void DrawCursorHook(DrawCursorOrig orig, Vector2 bonus, bool smart);
    private delegate void DrawCursorSingleOrig(SpriteBatch sb, Color color, float rot, float scale, Vector2 manualPosition, int cursorSlot, int specialMode);
    private delegate void DrawCursorSingleHook(DrawCursorSingleOrig orig, SpriteBatch sb, Color color, float rot, float scale, Vector2 manualPosition, int cursorSlot, int specialMode);

    private static Vector2 _lastPosition;
    private static bool _touchPressed;
    private static bool _touchInputActive;
    private static bool _menuPressHeld, _menuPressConsumed;
    private static int _menuPressMode;
    private static Terraria.UI.UIState? _menuPressState;
    [DllImport("main", EntryPoint = "tml_pocket_hardware_input_active")]
    private static extern int HardwareInputActive();
    [DllImport("main", EntryPoint = "tml_pocket_read_surface_mouse")]
    private static extern int ReadSurfaceMouse(out float x, out float y, out int buttons);
    private static bool _hasSurfaceMouseBridge = true;
    private static bool _hasHardwareInputBridge = true;
    private static int _syntheticWheelDelta;
    private static MouseState? _surfaceMouse;
    private static bool _usingHardwareMouse;
    private static long _hardwareMouseSeq;
    private static bool _hasNativeMouse;
    private static int _lastNativeMouseX, _lastNativeMouseY, _lastNativeScrollWheel;
    [ThreadStatic] private static bool _samplingNativeMouse;
    private static long _mouseInputCalls, _nextError;
    private static bool _lastDiagnosticPressed;
    private static bool _lastFinalPressed;
    private static long _pressedSamples, _releasedSamples, _finalPressedSamples;
    private static bool _nativeCursorHidden;
    private static long _nextAppContextRefreshMs;
    private static bool _cachedShowMouseCursor;
    private static Func<(Vector2 Position, bool Pressed)?>? _cachedSdlInput;
    private static Func<Vector2?>? _cachedMapRightClick;
    private static bool _mapRightDown;
    public static void Apply(List<IDisposable> hooks, Assembly tModLoaderAssembly)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var platform = typeof(Mouse).Assembly.GetType("Microsoft.Xna.Framework.SDL2_FNAPlatform", true)!;
        hooks.Add(new Hook(platform.GetMethod("OnIsMouseVisibleChanged", flags)!,
            (OnIsMouseVisibleChangedHook)OnIsMouseVisibleChangedHookImpl));
        hooks.Add(new Hook(typeof(PlayerInput).GetMethod("MouseInput", flags)!,
            (Action<Action>)PlayerInputMouseInputHook));
        var getState = typeof(Mouse).GetMethod("GetState", flags, null, Type.EmptyTypes, null)!;
        hooks.Add(new Hook(getState, (MouseGetStateHook)MouseGetStateHookImpl));
        foreach (var type in new[] { typeof(Main), typeof(Terraria.Utils) })
        {
            foreach (var method in type.GetMethods(flags).Where(method =>
                method.Name is "DrawCursor" or "DrawCursorSingle" or "DrawInterface_36_Cursor"))
            {
                hooks.Add(CreateCursorVisibilityHook(method));
            }
        }
        AppContext.SetData("MobileLauncher.HardwareMouseSeq", (Func<long>)(() => Volatile.Read(ref _hardwareMouseSeq)));
        AppContext.SetData("MobileLauncher.NotifySyntheticWheel", (Action<int>)(delta => Interlocked.Add(ref _syntheticWheelDelta, delta)));
        AppContext.SetData("MobileLauncher.SetShowMouseCursor", (Action<bool>)(visible => _cachedShowMouseCursor = visible));
        Patcher.Log("SDL3 finger input active. Gesture and hardware mouse bridge installed.");
    }

    private static IDisposable CreateCursorVisibilityHook(MethodInfo method)
    {
        ParameterInfo[] parameters = method.GetParameters();
        if (parameters.Length == 0 && method.ReturnType == typeof(void))
        {
            return new Hook(method, (Action<Action>)DrawCursorNoArgHook);
        }

        if (parameters.Length == 2 &&
            parameters[0].ParameterType == typeof(Vector2) &&
            parameters[1].ParameterType == typeof(bool) &&
            method.ReturnType == typeof(void))
        {
            return new Hook(method, (DrawCursorHook)DrawCursorMainHook);
        }

        if (parameters.Length == 7 &&
            parameters[0].ParameterType == typeof(SpriteBatch) &&
            parameters[1].ParameterType == typeof(Color) &&
            parameters[2].ParameterType == typeof(float) &&
            parameters[3].ParameterType == typeof(float) &&
            parameters[4].ParameterType == typeof(Vector2) &&
            parameters[5].ParameterType == typeof(int) &&
            parameters[6].ParameterType == typeof(int) &&
            method.ReturnType == typeof(void))
        {
            return new Hook(method, (DrawCursorSingleHook)DrawCursorSingleHookImpl);
        }

        return new RuntimeMethodHook(method, (_, next) =>
            ShouldShowMouseCursor() ? next() : null);
    }

    private static void RefreshAppContextCacheIfNeeded()
    {
        long now = Environment.TickCount64;
        if (now < _nextAppContextRefreshMs)
        {
            return;
        }
        _nextAppContextRefreshMs = now + 250;
        _cachedShowMouseCursor = AppContext.TryGetSwitch("MobileLauncher.ShowMouseCursor", out var visible) && visible;
        _cachedSdlInput = AppContext.GetData("MobileLauncher.SdlPointerInput") as Func<(Vector2 Position, bool Pressed)?>;
        _cachedMapRightClick = AppContext.GetData("MobileLauncher.MapRightClick") as Func<Vector2?>;
    }

    private static bool ShouldShowMouseCursor()
    {
        if (PlayerInput.UsingGamepad || _surfaceMouse.HasValue)
        {
            return true;
        }

        RefreshAppContextCacheIfNeeded();
        return _cachedShowMouseCursor;
    }

    private static void OnIsMouseVisibleChangedHookImpl(OnIsMouseVisibleChangedOrig orig, bool visible) =>
        HideNativeCursorPrefix();

    private static void PlayerInputMouseInputHook(Action original) => PlayerInputMouseInputPrefix();

    private static MouseState MouseGetStateHookImpl(MouseGetStateOrig orig)
    {
        var state = orig();
        if (_samplingNativeMouse)
        {
            return state;
        }

        MouseGetStatePostfix(ref state);
        return state;
    }

    private static MouseState ReadNativeMouseState()
    {
        _samplingNativeMouse = true;
        try
        {
            return Mouse.GetState();
        }
        finally
        {
            _samplingNativeMouse = false;
        }
    }

    private static void DrawCursorNoArgHook(Action orig)
    {
        if (ShouldShowMouseCursor()) orig();
    }

    private static void DrawCursorMainHook(DrawCursorOrig orig, Vector2 bonus, bool smart)
    {
        if (ShouldShowMouseCursor()) orig(bonus, smart);
    }

    private static void DrawCursorSingleHookImpl(
        DrawCursorSingleOrig orig,
        SpriteBatch sb,
        Color color,
        float rot,
        float scale,
        Vector2 manualPosition,
        int cursorSlot,
        int specialMode)
    {
        if (ShouldShowMouseCursor()) orig(sb, color, rot, scale, manualPosition, cursorSlot, specialMode);
    }

    private static bool ReadNativeHardwareInputActive()
    {
        if (!_hasHardwareInputBridge)
        {
            return false;
        }

        try
        {
            return HardwareInputActive() != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _hasHardwareInputBridge = false;
            return false;
        }
    }

    internal static bool ShouldAcceptFallbackHardwareMouse(
        bool isAndroid,
        bool nativeHardwareInputActive,
        bool hwAnyButton,
        bool hwMoved,
        bool hwScrolled)
    {
        if (isAndroid && !nativeHardwareInputActive)
        {
            return false;
        }

        return hwAnyButton || hwMoved || hwScrolled;
    }

    public static bool PlayerInputMouseInputPrefix()
    {
        try
        {
            _mouseInputCalls++;
            if (_mouseInputCalls == 1) Patcher.Log("Terraria input hook running.");

            RefreshAppContextCacheIfNeeded();
            var pointer = _cachedSdlInput?.Invoke();
            // FNA may have consumed a wheel event even while a finger owns the cursor.
            MouseState nativeMouse = ReadNativeMouseState();
            PlayerInput.ScrollWheelValue += nativeMouse.ScrollWheelValue;
            // Keep the native baseline current during surface-mouse and touch ownership.
            // Otherwise switching back to touch replays the last hardware movement.
            int syntheticDelta = Interlocked.Exchange(ref _syntheticWheelDelta, 0);
            bool moved = _hasNativeMouse && (nativeMouse.X != _lastNativeMouseX || nativeMouse.Y != _lastNativeMouseY);
            bool scrolled = _hasNativeMouse && nativeMouse.ScrollWheelValue != unchecked(_lastNativeScrollWheel + syntheticDelta);
            _lastNativeMouseX = nativeMouse.X;
            _lastNativeMouseY = nativeMouse.Y;
            _lastNativeScrollWheel = nativeMouse.ScrollWheelValue;
            _hasNativeMouse = true;
            var mapClick = _cachedMapRightClick?.Invoke();
            _mapRightDown = mapClick.HasValue;
            if (mapClick is Vector2 screen) pointer = (screen, false);
            int status = 0, buttons = 0;
            float x = 0, y = 0;
            if (_hasSurfaceMouseBridge)
            {
                try { status = ReadSurfaceMouse(out x, out y, out buttons); }
                catch (EntryPointNotFoundException) { _hasSurfaceMouseBridge = false; }
            }
            _surfaceMouse = null;
            if (status != 0 && (status == 2 || !PlayerInput.UsingGamepad))
            {
                // Android absolute positions are normalized in the game view. Map to the
                // backbuffer once, independent of FNA's cached SDL window dimensions.
                nativeMouse = SurfaceMouseState(x, y, buttons, nativeMouse.ScrollWheelValue,
                    PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight);
                _surfaceMouse = nativeMouse;
                _lastPosition = new Vector2(nativeMouse.X, nativeMouse.Y);
                _usingHardwareMouse = true;
                _touchInputActive = _touchPressed = _mapRightDown = false;
                pointer = null;
                if (status == 2) Interlocked.Increment(ref _hardwareMouseSeq);
            }
            else if (pointer is { } sample)
            {
                _lastPosition = sample.Position;
                _touchPressed = sample.Pressed;
                _touchInputActive = true;
                _usingHardwareMouse = false;
            }
            else
            {
                _touchInputActive = _touchPressed = false;
                bool hwAnyButton = nativeMouse.LeftButton == ButtonState.Pressed
                    || nativeMouse.RightButton == ButtonState.Pressed
                    || nativeMouse.MiddleButton == ButtonState.Pressed
                    || nativeMouse.XButton1 == ButtonState.Pressed
                    || nativeMouse.XButton2 == ButtonState.Pressed;
                bool android = OperatingSystem.IsAndroid();
                if ((hwAnyButton || moved || scrolled) && ShouldAcceptFallbackHardwareMouse(
                    android, android && ReadNativeHardwareInputActive(), hwAnyButton, moved, scrolled))
                {
                    _usingHardwareMouse = true;
                    Interlocked.Increment(ref _hardwareMouseSeq);
                    _lastPosition = new Vector2(nativeMouse.X, nativeMouse.Y);
                }
                else if (PlayerInput.UsingGamepad)
                {
                    _usingHardwareMouse = false;
                }
                else if (_usingHardwareMouse)
                {
                    _lastPosition = new Vector2(nativeMouse.X, nativeMouse.Y);
                }
            }
            var position = _lastPosition;
            var pressed = _touchPressed;
            if (!_nativeCursorHidden)
            {
                SDL2.SDL.SDL_ShowCursor(0);
                _nativeCursorHidden = true;
            }
            ApplyTouchToPlayerInput(position, pressed, pointer.HasValue, nativeMouse, _touchInputActive || _usingHardwareMouse);
            if (pressed) _pressedSamples++; else _releasedSamples++;
            bool edge = pressed != _lastDiagnosticPressed;
            _lastDiagnosticPressed = pressed;
            if (Patcher.ShouldTrace("adapter"))
            {
                Patcher.TraceMessage(
                    "adapter",
                    $"calls={_mouseInputCalls}, pressSamples={_pressedSamples}, releaseSamples={_releasedSamples}, " +
                    $"active={_touchInputActive}, pressed={pressed}, touch={position}, " +
                    $"surfaceMouse={_surfaceMouse.HasValue}, buttons={buttons}, rawScale={PlayerInput.RawMouseScale}, mouse={PlayerInput.MouseInfo.X},{PlayerInput.MouseInfo.Y}, " +
                    $"keys=[{string.Join(",", PlayerInput.MouseKeys)}], gameActive={Main.instance?.IsActive}, " +
                    $"menu={Main.gameMenu}/{Main.menuMode}, screen={Main.screenWidth}x{Main.screenHeight}",
                    edge);
            }
            return false;
        }
        catch (Exception ex)
        {
            ResetTouchState();
            PlayerInput.MouseKeys.Clear();
            PlayerInput.MouseInfoOld = PlayerInput.MouseInfo;
            PlayerInput.MouseInfo = default;
            ReportError("Touch adapter failed; mouse fallback is disabled", ex);
            return false;
        }
    }

    public static void FinalInputDiagnosticPostfix()
    {
        bool pressed = Main.mouseLeft;
        if (pressed) _finalPressedSamples++;
        bool edge = pressed != _lastFinalPressed;
        _lastFinalPressed = pressed;
        if (Patcher.ShouldTrace("terraria-input"))
        {
            Patcher.TraceMessage(
                "terraria-input",
                $"left={Main.mouseLeft}, leftRelease={Main.mouseLeftRelease}, " +
                $"triggerLeft={PlayerInput.Triggers.Current.MouseLeft}, pressedSamples={_finalPressedSamples}, " +
                $"mouse={Main.mouseX},{Main.mouseY}, inputMode={PlayerInput.CurrentInputMode}, " +
                $"gameActive={Main.instance?.IsActive}, menu={Main.gameMenu}/{Main.menuMode}",
                edge);
        }
    }

    public static void MouseGetStatePostfix(ref MouseState __result)
    {
        if (_surfaceMouse is { } mouse)
        {
            // Consumers of Mouse.GetState apply RawMouseScale themselves.
            var scale = PlayerInput.RawMouseScale;
            __result = new MouseState((int)MathF.Round(mouse.X / (scale.X > 0 ? scale.X : 1)),
                (int)MathF.Round(mouse.Y / (scale.Y > 0 ? scale.Y : 1)), __result.ScrollWheelValue,
                mouse.LeftButton, mouse.MiddleButton, mouse.RightButton, mouse.XButton1, mouse.XButton2);
            return;
        }
        bool blockMenuPress = MenuPressConsumed();
        if ((_usingHardwareMouse || PlayerInput.UsingGamepad) && !_touchInputActive && !blockMenuPress)
        {
            return;
        }

        // Give mouse readers the same release edge as PlayerInput.
        var ratio = PlayerInput.RawMouseScale;
        __result = new MouseState(
            (int)MathF.Round(_lastPosition.X / (ratio.X > 0 ? ratio.X : 1)),
            (int)MathF.Round(_lastPosition.Y / (ratio.Y > 0 ? ratio.Y : 1)),
            __result.ScrollWheelValue,
            blockMenuPress || _mapRightDown ? ButtonState.Released : _touchInputActive
                ? (_touchPressed ? ButtonState.Pressed : ButtonState.Released) : __result.LeftButton,
            __result.MiddleButton,
            _mapRightDown ? ButtonState.Pressed : __result.RightButton,
            __result.XButton1,
            __result.XButton2
        );
    }

    public static bool HideGameCursorPrefix()
    {
        SDL2.SDL.SDL_ShowCursor(0);
        return false;
    }

    public static bool SkipGameCursorLayer()
    {
        return false;
    }

    public static bool SkipDirectCursorTextureDraw()
    {
        return false;
    }

    public static bool HideNativeCursorPrefix()
    {
        SDL2.SDL.SDL_ShowCursor(0);
        _nativeCursorHidden = true;
        return false;
    }

    private static bool MenuPressConsumed()
    {
        // A held press belongs to the menu that received its DOWN. Widgets may
        // poll Mouse.GetState again after switching UIState in the same frame.
        if (!_menuPressHeld || _menuPressConsumed) return _menuPressConsumed;
        var state = Main.gameMenu && Main.menuMode == 888 ? Main.MenuUI?.CurrentState : null;
        bool fromHub = _menuPressState is Terraria.GameContent.UI.States.UIWorkshopHub;
        bool toHub = state is Terraria.GameContent.UI.States.UIWorkshopHub;
        if ((fromHub || toHub) && (!Main.hasFocus || Main.menuMode != _menuPressMode
            || !ReferenceEquals(state, _menuPressState)))
            _menuPressConsumed = true;
        return _menuPressConsumed;
    }

    private static void ApplyTouchToPlayerInput(Vector2 position, bool pressed, bool relative, MouseState nativeMouse, bool hasPointerInput)
    {
        bool primaryDown = pressed || (_usingHardwareMouse && nativeMouse.LeftButton == ButtonState.Pressed);
        if (!pressed) {
            _menuPressHeld = _menuPressConsumed = false;
            _menuPressState = null;
        } else if (!_menuPressHeld && Main.gameMenu && !ReadNativeHardwareInputActive()) {
            _menuPressHeld = true;
            _menuPressMode = Main.menuMode;
            _menuPressState = Main.menuMode == 888 ? Main.MenuUI?.CurrentState : null;
        }
        bool blockMenuPress = MenuPressConsumed();
        if (!hasPointerInput && PlayerInput.UsingGamepad)
        {
            // Keep Terraria's gamepad UI navigation cursor and input mode intact while touch and hardware mouse are idle.
            PlayerInput.MouseInfoOld = PlayerInput.MouseInfo;
            PlayerInput.MouseKeys.Clear();
            PlayerInput.Triggers.Current.UsedMovementKey = false;
            return;
        }
        var scaledPosition = _surfaceMouse.HasValue || !_usingHardwareMouse ? position : ScaleMousePosition(position);
        var scaledX = (int)scaledPosition.X;
        var scaledY = (int)scaledPosition.Y;
        var oldMouse = PlayerInput.MouseInfo;
        var leftButton = primaryDown && !blockMenuPress ? ButtonState.Pressed : ButtonState.Released;
        var mouseState = new MouseState(
            scaledX,
            scaledY,
            nativeMouse.ScrollWheelValue,
            leftButton,
            nativeMouse.MiddleButton,
            _mapRightDown ? ButtonState.Pressed : nativeMouse.RightButton,
            nativeMouse.XButton1,
            nativeMouse.XButton2
        );

        PlayerInput.MouseInfoOld = oldMouse;
        PlayerInput.MouseInfo = mouseState;

        var changed = scaledX != oldMouse.X || scaledY != oldMouse.Y
            || mouseState.LeftButton != oldMouse.LeftButton
            || mouseState.RightButton != oldMouse.RightButton
            || mouseState.MiddleButton != oldMouse.MiddleButton
            || mouseState.XButton1 != oldMouse.XButton1
            || mouseState.XButton2 != oldMouse.XButton2
            || mouseState.ScrollWheelValue != oldMouse.ScrollWheelValue;
        if (changed || relative)
        {
            PlayerInput.MouseX = scaledX;
            PlayerInput.MouseY = scaledY;
        }
        if (changed)
        {
            if (!PlayerInput.PreventFirstMousePositionGrab)
            {
                PlayerInput.SettingsForUI.SetCursorMode(CursorMode.Mouse);
            }

            PlayerInput.PreventFirstMousePositionGrab = false;
        }

        PlayerInput.MouseKeys.Clear();
        bool anyPressed = leftButton == ButtonState.Pressed
            || mouseState.RightButton == ButtonState.Pressed
            || mouseState.MiddleButton == ButtonState.Pressed
            || mouseState.XButton1 == ButtonState.Pressed
            || mouseState.XButton2 == ButtonState.Pressed;
        if (Main.instance != null && Main.instance.IsActive)
        {
            if (leftButton == ButtonState.Pressed) PlayerInput.MouseKeys.Add("Mouse1");
            if (mouseState.RightButton == ButtonState.Pressed) PlayerInput.MouseKeys.Add("Mouse2");
            if (mouseState.MiddleButton == ButtonState.Pressed) PlayerInput.MouseKeys.Add("Mouse3");
            if (mouseState.XButton1 == ButtonState.Pressed) PlayerInput.MouseKeys.Add("Mouse4");
            if (mouseState.XButton2 == ButtonState.Pressed) PlayerInput.MouseKeys.Add("Mouse5");
        }

        if (anyPressed || changed)
        {
            PlayerInput.CurrentInputMode = InputMode.Mouse;
        }
        PlayerInput.Triggers.Current.UsedMovementKey = false;
    }

    private static MouseState SurfaceMouseState(float x, float y, int buttons, int wheel, int width, int height)
    {
        ButtonState Button(int mask) => (buttons & mask) != 0 ? ButtonState.Pressed : ButtonState.Released;
        return new MouseState((int)MathF.Round(x * Math.Max(0, width - 1)), (int)MathF.Round(y * Math.Max(0, height - 1)),
            wheel, Button(1), Button(4), Button(2), Button(8), Button(16));
    }

    private static Vector2 ScaleMousePosition(Vector2 position)
    {
        return new Vector2(
            position.X * PlayerInput.RawMouseScale.X,
            position.Y * PlayerInput.RawMouseScale.Y
        );
    }

    private static void ResetTouchState()
    {
        _lastPosition = default;
        _surfaceMouse = null;
        _mapRightDown = false;
        _menuPressHeld = _menuPressConsumed = false;
        _menuPressState = null;
        _touchPressed = false;
        _touchInputActive = false;
        _usingHardwareMouse = false;
    }

    internal static void ReportHeartbeat()
    {
        // Read counters only. SDL polling and game state must stay on the game thread.
        Patcher.Log($"Heartbeat: tick={Environment.TickCount64}, " +
            $"mouseInputCalls={System.Threading.Volatile.Read(ref _mouseInputCalls)}, " +
            $"pressSamples={System.Threading.Volatile.Read(ref _pressedSamples)}, " +
            $"releaseSamples={System.Threading.Volatile.Read(ref _releasedSamples)}, " +
            $"finalPressedSamples={System.Threading.Volatile.Read(ref _finalPressedSamples)}.");
    }

    private static void ReportError(string message, Exception error)
    {
        long now = Environment.TickCount64;
        if (now < _nextError) return;
        _nextError = now + 5000;
        Patcher.Log($"{message}: {error}");
    }
}
