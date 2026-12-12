using Android.Content;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Icicle.Core;
using Icicle.Host.Native;

namespace Icicle.Published;

internal sealed class GameView : SurfaceView
{
    private readonly MobileInput _input;

    public GameView(Context context, MobileInput input) : base(context)
    {
        _input = input;
        Focusable = FocusableInTouchMode = true;
        input.ImeChanged += UpdateIme;
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null) return false;
        void Send(int i, TouchPhase phase) => _input.Touch(e.GetPointerId(i), phase, e.GetX(i), e.GetY(i));
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
            case MotionEventActions.PointerDown: Send(e.ActionIndex, TouchPhase.Start); break;
            case MotionEventActions.Move:
                for (int i = 0; i < e.PointerCount; i++) Send(i, TouchPhase.Move);
                break;
            case MotionEventActions.Up:
            case MotionEventActions.PointerUp: Send(e.ActionIndex, TouchPhase.End); break;
            case MotionEventActions.Cancel: _input.CancelTouches(); break;
        }
        return true;
    }

    public override bool OnCheckIsTextEditor() => true;

    public override IInputConnection OnCreateInputConnection(EditorInfo? info)
    {
        if (info is not null)
        {
            info.InputType = InputTypes.ClassText;
            info.ImeOptions = (ImeFlags)ImeAction.Done;
        }
        return new GameConnection(this, _input);
    }

    private void UpdateIme(HostImeState? state)
    {
        if (Context?.GetSystemService(Context.InputMethodService) is not InputMethodManager ime) return;
        if (state is null)
        {
            ime.HideSoftInputFromWindow(WindowToken, HideSoftInputFlags.None);
            return;
        }
        RequestFocus();
        ime.ShowSoftInput(this, ShowFlags.Implicit);
        if (state.Selection is { } selection) ime.UpdateSelection(this, selection.Start, selection.End, -1, -1);
    }

    private sealed class GameConnection(View view, MobileInput input) : BaseInputConnection(view, false)
    {
        public override bool SetComposingText(Java.Lang.ICharSequence? text, int newCursorPosition)
        {
            string value = text?.ToString() ?? "";
            input.Compose(value, newCursorPosition > 0 ? value.Length + newCursorPosition - 1 : newCursorPosition);
            return true;
        }

        public override bool CommitText(Java.Lang.ICharSequence? text, int newCursorPosition)
        {
            input.Commit(text?.ToString() ?? "");
            return true;
        }

        public override bool FinishComposingText()
        {
            input.CancelComposition();
            return true;
        }

        public override bool DeleteSurroundingText(int beforeLength, int afterLength)
        {
            for (int i = 0; i < Math.Min(beforeLength, 256); i++) Press("Backspace");
            for (int i = 0; i < Math.Min(afterLength, 256); i++) Press("Delete");
            return true;
        }

        public override bool PerformEditorAction(ImeAction actionCode)
        {
            Press("Enter");
            return true;
        }

        private void Press(string code)
        {
            input.Key(KeyPhase.Down, code, code);
            input.Key(KeyPhase.Up, code, code);
        }
    }
}
