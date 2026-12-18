using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using StealthWorkspace.Services;
using StealthWorkspace.Services.CloudSync;
using Windows.System;

namespace StealthWorkspace.Controls;

internal sealed record SignInResult(CloudSyncConfig? Account, string Email, string Server);

internal static class AccountSignIn
{
    private static Style Style(string key) => (Style)Application.Current.Resources[key];

    internal static async Task<SignInResult?> ShowAsync(XamlRoot host, bool setup, string? savedEmail = null, string? server = null,
        bool verifyCurrent = false, bool switchService = false)
    {
        var service = CloudSyncService.Instance;
        using var lifetime = new CancellationTokenSource();
        var panel = new StackPanel { Spacing = 14, Width = Math.Clamp(host.Size.Width - 112,240,346) };
        var dialog = WorkspaceDialogs.Details(host,switchService ? "切换到新版账号" : "登录 Stealth",panel);
        const string instructions = "输入邮箱获取验证码。首次验证后会自动创建账号。";
        const string legacyInstructions = "使用旧版服务的邮箱和原保险箱主密码继续。原有资料保留在旧服务。";
        var hint = new TextBlock { Text = instructions, TextWrapping = TextWrapping.Wrap,
            Style = Style("StealthCaptionStyle") };
        var email = new TextBox { Header = "邮箱", Text = savedEmail ?? "", PlaceholderText = "you@example.com", MaxLength=254 };
        AutomationProperties.SetAutomationId(email,"AccountEmail");
        var code = new PasswordBox { PlaceholderText = "6 位验证码", MaxLength=6, PasswordRevealMode=PasswordRevealMode.Hidden,
            CharacterSpacing=120, FontSize=(double)Application.Current.Resources["StealthReadingSize"], Visibility=Visibility.Collapsed };
        AutomationProperties.SetAutomationId(code,"AccountCode");
        AutomationProperties.SetName(code,"六位验证码");
        var action = new Button { Content = "发送验证码", HorizontalAlignment=HorizontalAlignment.Stretch,
            Style=Style("AccentButtonStyle"), MinHeight=38 };
        AutomationProperties.SetAutomationId(action,"AccountSubmit");
        var aux = new Grid();
        var back = new Button { Content="更换邮箱", Style=Style("SubtleButtonStyle"), Visibility=Visibility.Collapsed };
        var resend = new Button { Content="重新发送", HorizontalAlignment=HorizontalAlignment.Right,
            Style=Style("SubtleButtonStyle"), Visibility=Visibility.Collapsed };
        var custom = new Button { Content="服务器设置", Style=Style("SubtleButtonStyle"), HorizontalAlignment=HorizontalAlignment.Right };
        var switchMode = new Button { Content="旧版账号", Style=Style("SubtleButtonStyle") };
        AutomationProperties.SetAutomationId(switchMode,"LegacySignIn");
        var verification = new Border { Height = panel.Width < 330 ? 155 : 76, Visibility=Visibility.Collapsed };
        var address = new TextBox { Header="同步服务器",Text=string.IsNullOrWhiteSpace(server)?CloudSyncConfig.DefaultServerUrl:server,MaxLength=2048,
            Visibility=server is {Length:>0} && server!=CloudSyncConfig.DefaultServerUrl ? Visibility.Visible : Visibility.Collapsed };
        if (verifyCurrent)
        {
            email.IsReadOnly = true;
            address.IsReadOnly = true;
            switchMode.Visibility = custom.Visibility = Visibility.Collapsed;
            hint.Text = switchService
                ? "验证邮箱后，这台电脑将使用新版服务。旧云端副本和本机资料都会保留。确认同步范围前不会上传。"
                : "验证当前邮箱以继续。邮箱验证码只用于账号登录。";
        }
        AutomationProperties.SetAutomationId(address,"AccountServer");
        AutomationProperties.SetAutomationId(custom,"ServerSettings");
        AutomationProperties.SetAutomationId(back,"EditEmail");
        AutomationProperties.SetAutomationId(resend,"ResendCode");
        var status = new TextBlock { Style=Style("StealthCaptionStyle"), TextWrapping=TextWrapping.Wrap,Visibility=Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(status,Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        aux.Children.Add(back);
        aux.Children.Add(resend);
        aux.Children.Add(custom);
        aux.Children.Add(switchMode);
        panel.Children.Add(hint);
        panel.Children.Add(email);
        panel.Children.Add(address);
        panel.Children.Add(code);
        panel.Children.Add(verification);
        panel.Children.Add(status);
        panel.Children.Add(action);
        panel.Children.Add(aux);
        SignInResult? result = null;
        SignInChallenge? challenge = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        DateTime next = DateTime.MinValue;
        bool busy = false, requesting = false, closed = false;
        bool IsOldService() => CloudSyncConfig.IsLegacyService(address.Text);
        bool legacy = !verifyCurrent && IsOldService();
        void Tick()
        {
            int delay = Math.Max(0,(int)Math.Ceiling((next-DateTime.UtcNow).TotalSeconds));
            resend.IsEnabled = !busy && delay==0;
            resend.Content = delay==0 ? "重新发送" : $"重新发送 ({delay}s)";
            if (delay==0) timer.Stop();
        }
        timer.Tick += (_,_)=>Tick();
        void Caption()
        {
            action.Content = busy ? (requesting ? "正在发送…" : "正在验证…")
                : legacy ? "使用旧账号继续" : challenge==null ? "发送验证码" : switchService ? "验证并切换" : "验证并登录";
            action.IsEnabled = !busy;
            email.IsEnabled = address.IsEnabled = code.IsEnabled = back.IsEnabled = custom.IsEnabled = switchMode.IsEnabled = !busy;
            switchMode.Content = legacy ? "验证码登录" : "旧版账号";
            custom.Content = address.Visibility == Visibility.Visible ? "恢复默认" : "服务器设置";
            Tick();
        }
        void Reset()
        {
            if (verifyCurrent) return;
            challenge = null;
            legacy = IsOldService();
            code.Password="";
            code.Visibility = back.Visibility = resend.Visibility = status.Visibility = Visibility.Collapsed;
            email.Visibility = custom.Visibility = switchMode.Visibility = Visibility.Visible;
            address.Visibility = legacy || address.Text == CloudSyncConfig.DefaultServerUrl ? Visibility.Collapsed : Visibility.Visible;
            hint.Text = legacy ? legacyInstructions : instructions;
            timer.Stop();
            Caption();
        }
        void Error(string message)
        {
            status.Text=message;
            status.Visibility=Visibility.Visible;
        }
        async Task<string> VerifyHuman(Uri target, CancellationToken ct)
        {
            string previous = hint.Text;
            hint.Text = "完成安全验证后，将自动发送验证码。";
            action.Content = "正在验证…";
            try { return await AccountVerification.VerifyAsync(verification,target,ct); }
            finally
            {
                if (!closed) { hint.Text = previous; Caption(); }
            }
        }
        async Task Submit(bool again=false)
        {
            if (busy || closed) return;
            requesting = again || challenge==null;
            busy=true;
            status.Visibility=Visibility.Collapsed;
            Caption();
            try
            {
                if (legacy)
                {
                    result = new(null,CloudSyncService.ValidateEmail(email.Text),address.Text.Trim());
                    dialog.Hide();
                    return;
                }
                if (requesting)
                {
                    var pending=await CloudSyncService.RequestCodeAsync(email.Text,address.Text,lifetime.Token,VerifyHuman);
                    if (closed) return;
                    challenge=pending;
                    next=DateTime.UtcNow.AddSeconds(pending.Challenge.ResendSeconds);
                    int seconds = pending.Challenge.ExpiresSeconds;
                    string validity = seconds % 60 == 0 ? $"{seconds / 60} 分钟" : $"{seconds} 秒";
                    hint.Text=$"验证码已发往 {pending.Email}，{validity}内有效。";
                    email.Visibility = custom.Visibility = switchMode.Visibility = address.Visibility = Visibility.Collapsed;
                    code.Visibility = resend.Visibility = Visibility.Visible;
                    back.Visibility = verifyCurrent ? Visibility.Collapsed : Visibility.Visible;
                    code.Password="";
                    timer.Start();
                    UiMotion.Reveal(code,MotionCue.Fade);
                }
                else
                {
                    string digits=code.Password;
                    code.Password="";
                    var cfg=await service.VerifyMailboxAsync(challenge!,digits,lifetime.Token);
                    if (closed) { _=CloudSyncService.AbandonLoginAsync(cfg); return; }
                    result=new(cfg,cfg.Email,cfg.EffectiveServerUrl);
                    dialog.Hide();
                }
            }
            catch (NotSupportedException e) when (!closed && !CloudSyncConfig.IsOfficialService(address.Text))
            {
                legacy = !verifyCurrent;
                Error(verifyCurrent ? "当前服务尚未开放邮箱验证，请稍后再试。" : e.Message);
            }
            catch (Exception e)
            {
                if (!closed) Error(CloudSyncService.UserMessage(e));
            }
            finally
            {
                busy=false;
                if (!closed && result==null)
                {
                    Caption();
                    if (challenge!=null) code.Focus(FocusState.Programmatic);
                    else if (!verifyCurrent && string.IsNullOrWhiteSpace(email.Text)) email.Focus(FocusState.Programmatic);
                    else action.Focus(FocusState.Programmatic);
                }
            }
        }
        Reset();
        email.TextChanged += (_,_)=> { if (!busy) status.Visibility = Visibility.Collapsed; };
        address.TextChanged += (_,_)=> {
            if (busy || verifyCurrent) return;
            legacy = IsOldService();
            hint.Text = legacy ? legacyInstructions : instructions;
            status.Visibility=Visibility.Collapsed;
            Caption();
        };
        switchMode.Click += (_,_)=> {
            address.Text = legacy ? CloudSyncConfig.DefaultServerUrl : CloudSyncConfig.LegacyServerUrl;
            Reset();
            email.Focus(FocusState.Programmatic);
        };
        action.Click += async (_,_)=>await Submit();
        back.Click += (_,_)=>{Reset();email.Focus(FocusState.Programmatic);};
        resend.Click += async (_,_)=>await Submit(true);
        custom.Click += (_,_)=> {
            if (address.Visibility==Visibility.Visible)
            {
                address.Text=CloudSyncConfig.DefaultServerUrl;
                Reset();
                return;
            }
            address.Visibility=Visibility.Visible;
            Caption();
            address.Focus(FocusState.Programmatic);
        };
        email.KeyDown += async (_,args)=>{ if(args.Key==VirtualKey.Enter){args.Handled=true;await Submit();} };
        code.PasswordChanged += (_,_)=>{
            if(!busy && code.Password.Length==6) code.DispatcherQueue.TryEnqueue(async ()=>{
                if(!busy && !closed && code.Password.Length==6) await Submit();
            });
        };
        dialog.Opened += (_,_)=>email.DispatcherQueue.TryEnqueue(()=>
        {
            if (!closed && email.IsLoaded) email.Focus(FocusState.Programmatic);
        });
        dialog.Closing += (_,_)=> { closed=true;timer.Stop(); lifetime.Cancel(); code.Password=""; };
        try
        {
            await WorkspaceDialogs.ShowAsync(dialog,allowOnLockPage:setup);
            return result;
        }
        finally { closed=true;timer.Stop();lifetime.Cancel();code.Password=""; }
    }

    internal static async Task<string?> AskPasswordAsync(XamlRoot host, bool setup, string title = "恢复云端保险箱",
        string detail = "输入原保险箱主密码进行验证。恢复完成后，请在锁屏重新解锁。", string submit="验证并恢复")
    {
        var content=new StackPanel { Spacing=12, MaxWidth=348 };
        var password=new PasswordBox { Header="原保险箱主密码",PasswordRevealMode=PasswordRevealMode.Hidden,MaxLength=1024 };
        AutomationProperties.SetAutomationId(password,"CloudVaultPassword");
        content.Children.Add(new TextBlock {Text=detail,TextWrapping=TextWrapping.Wrap,Style=Style("StealthCaptionStyle")});
        content.Children.Add(password);
        var d = new ContentDialog { Title=title,Content=content, XamlRoot=host, PrimaryButtonText=submit,
            DefaultButton=ContentDialogButton.Primary, CloseButtonText="取消", IsPrimaryButtonEnabled=false };
        password.PasswordChanged += (_,_)=>d.IsPrimaryButtonEnabled=password.Password.Length>0;
        d.Opened += (_,_)=>password.Focus(FocusState.Programmatic);
        try {return await WorkspaceDialogs.ShowAsync(d,allowOnLockPage:setup)==ContentDialogResult.Primary ? password.Password : null;}
        finally {password.Password="";}
    }
}
