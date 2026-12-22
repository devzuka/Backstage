// A stand-in for a game or background app. The first argument picks how it behaves when asked to close.
Application.Run(new Dummy(args.Length > 0 ? args[0] : "polite"));

class Dummy : Form
{
    readonly string mode;
    public Dummy(string mode)
    {
        this.mode = mode;
        Text = "Backstage test: " + mode; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; Location = new(-4000, -4000); Size = new(200, 100);
    }
    protected override bool ShowWithoutActivation => true;

    // "tray" and "stubborn" never show a window, like most background apps.
    protected override void SetVisibleCore(bool value)
    {
        if (!IsHandleCreated) CreateHandle();
        base.SetVisibleCore(value && mode is not ("tray" or "stubborn"));
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case 0x11: m.Result = mode == "unsaved" ? 0 : 1; return;                                    // may I close you?
            case 0x16: if (m.WParam != 0 && mode is "polite" or "tray") Environment.Exit(0); return;    // close now
            case 0x10 when mode is "unsaved" or "stubborn": return;                                     // window's X
        }
        base.WndProc(ref m);
    }
}
