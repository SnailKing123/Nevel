using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Verse;
using UnityEngine;

namespace RimTouchTrackpadBridge
{
    public sealed class TrackpadBridgeMod : Mod
    {
        public TrackpadBridgeMod(ModContentPack content) : base(content)
        {
            var host = new GameObject("RimTouchTrackpadBridge");
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.AddComponent<TrackpadBridgeBehaviour>();
            Log.Message("[RimTouch Trackpad Bridge] Loaded; waiting for the game window.");
        }
    }

    public sealed class TrackpadBridgeBehaviour : MonoBehaviour
    {
        private const uint WM_KILLFOCUS = 0x0008;
        private const uint WM_ACTIVATEAPP = 0x001C;
        private const uint WM_NCDESTROY = 0x0082;
        private const uint WM_MOUSEMOVE = 0x0200;
        private const uint WM_MOUSEWHEEL = 0x020A;
        private const uint WM_MBUTTONDOWN = 0x0207;
        private const uint WM_MBUTTONUP = 0x0208;
        private const uint WM_POINTERUPDATE = 0x0245;
        private const uint WM_POINTERDOWN = 0x0246;
        private const uint WM_POINTERUP = 0x0247;
        private const uint WM_POINTERCAPTURECHANGED = 0x024C;

        private const uint PT_TOUCHPAD = 5;
        private const uint POINTER_FLAG_INCONTACT = 0x00000004;
        private const uint MK_MBUTTON = 0x0010;
        private const int GWLP_WNDPROC = -4;

        // Values are in the screen-pixel space obtained by scaling touchpad-relative
        // HIMETRIC deltas with GetPointerDeviceRects. Adjust these constants if needed.
        private const float PAN_DEADZONE = 0.45f;
        private const float PINCH_DEADZONE = 2.5f;
        private const float PINCH_TO_PAN_RATIO = 1.25f;
        private const float PINCH_WHEEL_SCALE = 4.0f;
        private const float INERTIA_DAMPING = 7.0f;
        private const float INERTIA_STOP_SPEED = 32.0f;
        private const float INERTIA_MAX_SPEED = 2200.0f;

        private IntPtr _hwnd;
        private IntPtr _oldWndProc;
        private WndProcDelegate _wndProcDelegate;
        private bool _attached;
        private bool _unsupported;
        private int _attachFrames;

        private bool _gestureActive;
        private bool _dragging;
        private bool _inertiaActive;
        private Point _virtualCursor;
        private float _lastCenterX;
        private float _lastCenterY;
        private float _lastDistance;
        private long _lastInputTimestamp;
        private float _velocityX;
        private float _velocityY;
        private float _wheelRemainder;
        private IntPtr _scaleDevice;
        private float _deviceScaleX;
        private float _deviceScaleY;

        private bool _loggedPointer;
        private bool _loggedTwoFinger;
        private int _pointerDiagnosticCount;
        private int _wheelDiagnosticCount;

        private void Awake()
        {
            _wndProcDelegate = WindowProc;
        }

        private void Update()
        {
            if (!_attached && !_unsupported)
            {
                _attachFrames++;
                if (_attachFrames >= 30)
                {
                    _attachFrames = 0;
                    TryAttach();
                }
            }

            if (_inertiaActive)
                UpdateInertia();
        }

        private void TryAttach()
        {
            Process process = null;
            try
            {
                process = Process.GetCurrentProcess();
                process.Refresh();
                IntPtr hwnd = process.MainWindowHandle;
                if (hwnd == IntPtr.Zero || hwnd == _hwnd)
                    return;

                IntPtr delegatePtr = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
                SetNativeLastError(0);
                IntPtr previous = SetWindowLongPtr(hwnd, GWLP_WNDPROC, delegatePtr);
                int error = Marshal.GetLastWin32Error();
                if (previous == IntPtr.Zero && error != 0)
                {
                    Log.Warning("[RimTouch Trackpad Bridge] Could not attach window procedure. Win32 error: " + error);
                    return;
                }

                bool registered;
                try
                {
                    registered = RegisterTouchpadCapableWindow(hwnd, true);
                }
                catch (EntryPointNotFoundException)
                {
                    SetWindowLongPtr(hwnd, GWLP_WNDPROC, previous);
                    _unsupported = true;
                    Log.Warning("[RimTouch Trackpad Bridge] RegisterTouchpadCapableWindow is unavailable. Windows 11 is required.");
                    return;
                }

                if (!registered)
                {
                    error = Marshal.GetLastWin32Error();
                    SetWindowLongPtr(hwnd, GWLP_WNDPROC, previous);
                    _unsupported = true;
                    Log.Warning("[RimTouch Trackpad Bridge] Windows rejected touchpad registration. Win32 error: " + error);
                    return;
                }

                _hwnd = hwnd;
                _oldWndProc = previous;
                _attached = true;
                Log.Message("[RimTouch Trackpad Bridge] Attached to the RimWorld window hwnd=0x" +
                    hwnd.ToInt64().ToString("X") + "; registered for Precision Touchpad input.");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTouch Trackpad Bridge] Attach failed: " + ex.Message);
            }
            finally
            {
                if (process != null)
                    process.Dispose();
            }
        }

        private IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (message == WM_KILLFOCUS || (message == WM_ACTIVATEAPP && wParam == IntPtr.Zero) ||
                    message == WM_POINTERCAPTURECHANGED)
                {
                    StopGestureImmediately();
                }
                else if (message == WM_POINTERDOWN || message == WM_POINTERUPDATE || message == WM_POINTERUP)
                {
                    if (_pointerDiagnosticCount < 32)
                    {
                        uint diagnosticId = unchecked((uint)(wParam.ToInt64() & 0xFFFF));
                        uint diagnosticType = 0;
                        bool diagnosticOk = GetPointerType(diagnosticId, out diagnosticType);
                        _pointerDiagnosticCount++;
                        Log.Message("[RimTouch Trackpad Bridge] Raw WM_POINTER message=" + message +
                            " id=" + diagnosticId + " GetPointerType=" + diagnosticOk +
                            " type=" + diagnosticType + " hwnd=" + hwnd.ToInt64().ToString("X"));
                    }

                    if (HandleTouchpadPointer(message, wParam))
                        return IntPtr.Zero;
                }
                else if (message == WM_MOUSEWHEEL)
                {
                    if (_wheelDiagnosticCount < 16)
                    {
                        int wheelDelta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
                        _wheelDiagnosticCount++;
                        Log.Message("[RimTouch Trackpad Bridge] Raw WM_MOUSEWHEEL delta=" + wheelDelta);
                    }
                }
                else if (message == WM_NCDESTROY)
                {
                    StopGestureImmediately();
                    IntPtr previous = _oldWndProc;
                    IntPtr result = previous != IntPtr.Zero
                        ? CallWindowProc(previous, hwnd, message, wParam, lParam)
                        : DefWindowProc(hwnd, message, wParam, lParam);
                    _attached = false;
                    _hwnd = IntPtr.Zero;
                    _oldWndProc = IntPtr.Zero;
                    return result;
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTouch Trackpad Bridge] Pointer handler failed: " + ex.Message);
                StopGestureImmediately();
            }

            return _oldWndProc != IntPtr.Zero
                ? CallWindowProc(_oldWndProc, hwnd, message, wParam, lParam)
                : DefWindowProc(hwnd, message, wParam, lParam);
        }

        private bool HandleTouchpadPointer(uint message, IntPtr wParam)
        {
            uint pointerId = unchecked((uint)(wParam.ToInt64() & 0xFFFF));
            uint pointerType;
            if (!GetPointerType(pointerId, out pointerType) || pointerType != PT_TOUCHPAD)
                return false;

            if (!_loggedPointer)
            {
                _loggedPointer = true;
                Log.Message("[RimTouch Trackpad Bridge] First PT_TOUCHPAD message received.");
            }

            if (message == WM_POINTERUP)
            {
                FinishFingerGesture();
                SkipPointerFrameMessages(pointerId);
                return true;
            }

            if (!IsGameWindowForegroundAndCursorInside())
            {
                StopGestureImmediately();
                return false;
            }

            float centerX, centerY, distance;
            int contacts;
            if (!TryReadLatestFrame(pointerId, out centerX, out centerY, out distance, out contacts))
            {
                if (_gestureActive)
                {
                    SkipPointerFrameMessages(pointerId);
                    return true;
                }
                return false;
            }

            if (contacts < 2)
            {
                if (_gestureActive)
                    FinishFingerGesture();
                SkipPointerFrameMessages(pointerId);
                return true;
            }

            if (!_loggedTwoFinger)
            {
                _loggedTwoFinger = true;
                Log.Message("[RimTouch Trackpad Bridge] Two-finger frame detected.");
            }

            long now = Stopwatch.GetTimestamp();
            if (!_gestureActive)
            {
                _inertiaActive = false;
                EndMouseDrag();
                _gestureActive = true;
                _lastCenterX = centerX;
                _lastCenterY = centerY;
                _lastDistance = distance;
                _lastInputTimestamp = now;
                _velocityX = 0f;
                _velocityY = 0f;
                _wheelRemainder = 0f;
                GetCursorPos(out _virtualCursor);
            }
            else
            {
                float dx = centerX - _lastCenterX;
                float dy = centerY - _lastCenterY;
                float centerDelta = (float)Math.Sqrt(dx * dx + dy * dy);
                float distanceDelta = distance - _lastDistance;
                bool pinch = Math.Abs(distanceDelta) >= PINCH_DEADZONE &&
                             Math.Abs(distanceDelta) > centerDelta * PINCH_TO_PAN_RATIO;

                if (pinch)
                {
                    EndMouseDrag();
                    _velocityX = 0f;
                    _velocityY = 0f;
                    PostWheelFromPinch(distanceDelta);
                }
                else if (centerDelta >= PAN_DEADZONE)
                {
                    if (!_dragging)
                        BeginMouseDrag();

                    if (_dragging)
                    {
                        MoveMouseDrag(dx, dy);
                        double elapsed = (now - _lastInputTimestamp) / (double)Stopwatch.Frequency;
                        if (elapsed >= 0.002 && elapsed <= 0.15)
                        {
                            _velocityX = Clamp(dx / (float)elapsed, -INERTIA_MAX_SPEED, INERTIA_MAX_SPEED);
                            _velocityY = Clamp(dy / (float)elapsed, -INERTIA_MAX_SPEED, INERTIA_MAX_SPEED);
                        }
                    }
                }

                _lastCenterX = centerX;
                _lastCenterY = centerY;
                _lastDistance = distance;
                _lastInputTimestamp = now;
            }

            SkipPointerFrameMessages(pointerId);
            return true;
        }

        private bool TryReadLatestFrame(uint pointerId, out float centerX, out float centerY,
            out float distance, out int contacts)
        {
            centerX = centerY = distance = 0f;
            contacts = 0;

            uint frameCount = 0;
            uint pointerCount = 0;
            if (!GetPointerFrameTouchpadInfoHistory(pointerId, ref frameCount, ref pointerCount, IntPtr.Zero))
                return false;
            if (frameCount == 0 || pointerCount < 2 || pointerCount > 16)
                return false;

            int total = checked((int)(frameCount * pointerCount));
            if (total <= 0 || total > 512)
                return false;

            int itemSize = Marshal.SizeOf(typeof(POINTER_TOUCH_INFO));
            IntPtr buffer = Marshal.AllocHGlobal(itemSize * total);
            try
            {
                if (!GetPointerFrameTouchpadInfoHistory(pointerId, ref frameCount, ref pointerCount, buffer))
                    return false;

                int frameOffset = checked((int)((frameCount - 1) * pointerCount));
                Point first = new Point();
                Point second = new Point();
                IntPtr device = IntPtr.Zero;

                for (int i = 0; i < pointerCount; i++)
                {
                    IntPtr item = IntPtr.Add(buffer, (frameOffset + i) * itemSize);
                    POINTER_TOUCH_INFO info = (POINTER_TOUCH_INFO)Marshal.PtrToStructure(item, typeof(POINTER_TOUCH_INFO));
                    if (info.pointerInfo.pointerType != PT_TOUCHPAD ||
                        (info.pointerInfo.pointerFlags & POINTER_FLAG_INCONTACT) == 0)
                        continue;

                    if (device == IntPtr.Zero)
                        device = info.pointerInfo.sourceDevice;

                    // Touchpad HIMETRIC coordinates are contact positions relative to the pad.
                    Point p = info.pointerInfo.ptHimetricLocation;
                    if (contacts == 0) first = p;
                    else if (contacts == 1) second = p;
                    contacts++;
                }

                if (contacts < 2)
                    return true;

                float sx, sy;
                if (!TryGetTouchpadScale(device, out sx, out sy))
                    return false;

                centerX = ((float)first.X + second.X) * 0.5f * sx;
                centerY = ((float)first.Y + second.Y) * 0.5f * sy;
                float dx = (second.X - first.X) * sx;
                float dy = (second.Y - first.Y) * sy;
                distance = (float)Math.Sqrt(dx * dx + dy * dy);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private bool TryGetTouchpadScale(IntPtr device, out float sx, out float sy)
        {
            sx = sy = 0f;
            if (device == IntPtr.Zero)
                return false;

            if (_scaleDevice != device || _deviceScaleX <= 0f || _deviceScaleY <= 0f)
            {
                RECT deviceRect, virtualScreen;
                if (!GetPointerDeviceRects(device, out deviceRect, out virtualScreen))
                {
                    Log.Warning("[RimTouch Trackpad Bridge] GetPointerDeviceRects failed: " + Marshal.GetLastWin32Error());
                    return false;
                }

                float deviceWidth = deviceRect.Right - deviceRect.Left;
                float deviceHeight = deviceRect.Bottom - deviceRect.Top;
                float screenWidth = virtualScreen.Right - virtualScreen.Left;
                float screenHeight = virtualScreen.Bottom - virtualScreen.Top;
                if (deviceWidth <= 0f || deviceHeight <= 0f || screenWidth <= 0f || screenHeight <= 0f)
                    return false;

                _deviceScaleX = screenWidth / deviceWidth;
                _deviceScaleY = screenHeight / deviceHeight;
                _scaleDevice = device;
            }

            sx = _deviceScaleX;
            sy = _deviceScaleY;
            return true;
        }

        private bool IsGameWindowForegroundAndCursorInside()
        {
            if (_hwnd == IntPtr.Zero || GetForegroundWindow() != _hwnd)
                return false;
            Point cursor;
            RECT rect;
            return GetCursorPos(out cursor) && GetWindowRect(_hwnd, out rect) &&
                   cursor.X >= rect.Left && cursor.X < rect.Right &&
                   cursor.Y >= rect.Top && cursor.Y < rect.Bottom;
        }

        private void BeginMouseDrag()
        {
            if (_hwnd == IntPtr.Zero || !GetCursorPos(out _virtualCursor))
                return;
            _dragging = true;
            PostMouseMessage(WM_MBUTTONDOWN, MK_MBUTTON);
        }

        private void MoveMouseDrag(float dx, float dy)
        {
            _virtualCursor.X += (int)Math.Round(dx);
            _virtualCursor.Y += (int)Math.Round(dy);
            PostMouseMessage(WM_MOUSEMOVE, MK_MBUTTON);
        }

        private void EndMouseDrag()
        {
            if (!_dragging)
                return;
            PostMouseMessage(WM_MBUTTONUP, 0);
            _dragging = false;
        }

        private void PostMouseMessage(uint message, uint keys)
        {
            if (_hwnd == IntPtr.Zero)
                return;
            Point client = _virtualCursor;
            ScreenToClient(_hwnd, ref client);
            PostMessage(_hwnd, message, new IntPtr(keys), MakeLParam(client.X, client.Y));
        }

        private void PostWheelFromPinch(float distanceDelta)
        {
            _wheelRemainder += distanceDelta * PINCH_WHEEL_SCALE;
            int delta = (int)Math.Round(_wheelRemainder);
            if (delta == 0)
                return;
            delta = Math.Max(-120, Math.Min(120, delta));
            _wheelRemainder -= delta;
            long packed = ((long)(ushort)(short)delta) << 16;
            PostMessage(_hwnd, WM_MOUSEWHEEL, new IntPtr(packed), MakeLParam(_virtualCursor.X, _virtualCursor.Y));
        }

        private void FinishFingerGesture()
        {
            _gestureActive = false;
            _lastInputTimestamp = 0;
            if (_dragging && (float)Math.Sqrt(_velocityX * _velocityX + _velocityY * _velocityY) >= INERTIA_STOP_SPEED)
                _inertiaActive = true;
            else
            {
                _inertiaActive = false;
                EndMouseDrag();
            }
        }

        private void UpdateInertia()
        {
            float dt = Time.unscaledDeltaTime;
            if (dt <= 0f) return;
            if (dt > 0.08f) dt = 0.08f;

            float dx = _velocityX * dt;
            float dy = _velocityY * dt;
            if (_dragging && (Math.Abs(dx) >= 0.1f || Math.Abs(dy) >= 0.1f))
                MoveMouseDrag(dx, dy);

            float damping = Mathf.Exp(-INERTIA_DAMPING * dt);
            _velocityX *= damping;
            _velocityY *= damping;
            if ((float)Math.Sqrt(_velocityX * _velocityX + _velocityY * _velocityY) < INERTIA_STOP_SPEED)
            {
                _inertiaActive = false;
                _velocityX = _velocityY = 0f;
                EndMouseDrag();
            }
        }

        private void StopGestureImmediately()
        {
            _gestureActive = false;
            _inertiaActive = false;
            _velocityX = _velocityY = 0f;
            EndMouseDrag();
        }

        private void OnDestroy()
        {
            StopGestureImmediately();
            if (_hwnd != IntPtr.Zero)
            {
                try
                {
                    RegisterTouchpadCapableWindow(_hwnd, false);
                    IntPtr current = GetWindowLongPtr(_hwnd, GWLP_WNDPROC);
                    IntPtr own = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
                    if (current == own && _oldWndProc != IntPtr.Zero)
                        SetWindowLongPtr(_hwnd, GWLP_WNDPROC, _oldWndProc);
                }
                catch { }
            }
        }

        private static float Clamp(float value, float min, float max)
        {
            return Math.Max(min, Math.Min(max, value));
        }

        private static IntPtr MakeLParam(int x, int y)
        {
            int packed = (x & 0xFFFF) | ((y & 0xFFFF) << 16);
            return new IntPtr(packed);
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct Point { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINTER_INFO
        {
            public uint pointerType, pointerId, frameId, pointerFlags;
            public IntPtr sourceDevice, hwndTarget;
            public Point ptPixelLocation, ptHimetricLocation, ptPixelLocationRaw, ptHimetricLocationRaw;
            public uint dwTime, historyCount;
            public int inputData;
            public uint dwKeyStates;
            public ulong performanceCount;
            public uint buttonChangeType;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINTER_TOUCH_INFO
        {
            public POINTER_INFO pointerInfo;
            public uint touchFlags, touchMask;
            public RECT rcContact, rcContactRaw;
            public uint orientation, pressure;
        }

        [DllImport("user32.dll", EntryPoint = "#2689", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterTouchpadCapableWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool enable);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPointerType(uint pointerId, out uint pointerType);

        [DllImport("user32.dll", EntryPoint = "#2694", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPointerFrameTouchpadInfoHistory(uint pointerId, ref uint frameCount, ref uint pointerCount, IntPtr pointerInfo);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPointerDeviceRects(IntPtr device, out RECT deviceRect, out RECT displayRect);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SkipPointerFrameMessages(uint pointerId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out Point point);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ScreenToClient(IntPtr hwnd, ref Point point);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "CallWindowProcW", SetLastError = true)]
        private static extern IntPtr CallWindowProc(IntPtr previousProc, IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW", SetLastError = true)]
        private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr newValue);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
        private static extern int SetWindowLong32(IntPtr hwnd, int index, IntPtr newValue);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
        private static extern IntPtr GetWindowLong32(IntPtr hwnd, int index);

        [DllImport("kernel32.dll")]
        private static extern void SetLastError(uint errorCode);

        private static void SetNativeLastError(uint value) { SetLastError(value); }

        private static IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value)
        {
            return IntPtr.Size == 8
                ? SetWindowLongPtr64(hwnd, index, value)
                : new IntPtr(SetWindowLong32(hwnd, index, value));
        }

        private static IntPtr GetWindowLongPtr(IntPtr hwnd, int index)
        {
            return IntPtr.Size == 8
                ? GetWindowLongPtr64(hwnd, index)
                : GetWindowLong32(hwnd, index);
        }
    }
}