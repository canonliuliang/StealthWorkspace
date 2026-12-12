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

    internal static async Task<SignInResult?> ShowAsync(XamlRoot host, bool setup, string? savedEmail = null, string? server = null, bool verifyCurrent = false)
    {
        var service = CloudSyncService.Instance;
        using var lifetime = new CancellationTokenSource();
        var panel = new StackPanel { Spacing = 14, Width = Math.Clamp(host.Size.Width - 112,240,346) };
        var dialog = WorkspaceDialogs.Details(host,"登录 Stealth",panel);
        var hint = new TextBlock { Text = "输入邮箱获取验证码。首次验证后会自动创建账号。", TextWrapping = TextWrapping.Wrap,
            Style = Style("StealthCaptionStyle") };
        var email = new TextBox { Header = "邮箱", Text = savedEmail ?? "", PlaceholderText = "you@example.com", MaxLength=254 };
        AutomationProperties.SetAutomationId(email,"AccountEmail");
        var code = new PasswordBox { PlaceholderText = "6 位验证码", MaxLength=6, PasswordRevealMode=PasswordRevealMode.Hidden,
            CharacterSpacing=180, FontSize=16, Visibility=Visibility.Collapsed };
        AutomationProperties.SetAutomationId(code,"AccountCode");
        AutomationProperties.SetName(code,"六位验证码");
        var action = new Button { Content = "发送验证码", HorizontalAlignment=HorizontalAlignment.Stretch,
            Style=Style("AccentButtonStyle"), MinHeight=38 };
        AutomationProperties.SetAutomationId(action,"AccountSubmit");
        var aux = new Grid();
        var back = new Button { Content="更换邮箱", Style=Style("SubtleButtonStyle"), Visibility=Visibility.Collapsed };
        var resend = new Button { Content="重新发送", HorizontalAlignment=HorizontalAlignment.Right,
            Style=Style("SubtleButtonStyle"), Visibility=Visibility.Collapsed };
        var custom = new Button { Content="服务器设置", Style=Style("SubtleButtonStyle"), HorizontalAlignment=HorizontalAlignment.Center };
        var address = new TextBox { Header="同步服务器",Text=string.IsNullOrWhiteSpace(server)?CloudSyncConfig.DefaultServerUrl:server,MaxLength=2048,
            Visibility=server is {Length:>0} && server!=CloudSyncConfig.DefaultServerUrl ? Visibility.Visible : Visibility.Collapsed };
        if (verifyCurrent)
        {
            email.IsReadOnly = true;
            address.IsReadOnly = true;
            custom.Visibility = Visibility.Collapsed;
            hint.Text = "验证当前邮箱以继续。邮箱验证码只用于账号登录。";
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
        panel.Children.Add(hint);
        panel.Children.Add(email);
        panel.Children.Add(address);
        panel.Children.Add(code);
        panel.Children.Add(status);
        panel.Children.Add(action);
        panel.Children.Add(aux);
        SignInResult? result = null;
        SignInChallenge? challenge = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        DateTime next = DateTime.MinValue;
        bool busy = false, legacy = false, closed = false;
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
            action.Content = busy ? (challenge==null ? "正在发送…" : "正在验证…")
                : legacy ? "使用旧账号继续" : challenge==null ? "发送验证码" : "验证并登录";
            action.IsEnabled = !busy;
            email.IsEnabled = address.IsEnabled = code.IsEnabled = back.IsEnabled = custom.IsEnabled = !busy;
            Tick();
        }
        void Reset()
        {
            if (verifyCurrent) return;
            challenge = null;
            legacy = false;
            code.Password="";
            code.Visibility = back.Visibility = resend.Visibility = status.Visibility = Visibility.Collapsed;
            email.Visibility = custom.Visibility = Visibility.Visible;
            address.Visibility = address.Text == CloudSyncConfig.DefaultServerUrl ? Visibility.Collapsed : Visibility.Visible;
            hint.Text="输入邮箱获取验证码。首次验证后会自动创建账号。";
            timer.Stop();
            Caption();
        }
        void Error(string message)
        {
            status.Text=message;
            status.Visibility=Visibility.Visible;
        }
        async Task Submit(bool again=false)
        {
            if (busy || closed) return;
            if (legacy)
            {
                result = new(null,CloudSyncCrypto.NormalizeEmail(email.Text),address.Text.Trim());
                dialog.Hide();
                return;
            }
            bool requesting = again || challenge==null;
            busy=true;
            status.Visibility=Visibility.Collapsed;
            Caption();
            try
            {
                if (requesting)
                {
                    var pending=await CloudSyncService.RequestCodeAsync(email.Text,address.Text,lifetime.Token);
                    if (closed) return;
                    challenge=pending;
                    next=DateTime.UtcNow.AddSeconds(pending.Challenge.ResendSeconds);
                    hint.Text="验证码已发往 "+pending.Email+"，5 分钟内有效。";
                    email.Visibility = custom.Visibility = address.Visibility = Visibility.Collapsed;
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
            catch (NotSupportedException e) when (!closed)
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
                }
            }
        }
        email.TextChanged += (_,_)=> { if(legacy) Reset(); };
        address.TextChanged += (_,_)=> { if(legacy) Reset(); };
        action.Click += async (_,_)=>await Submit();
        back.Click += (_,_)=>{Reset();email.Focus(FocusState.Programmatic);};
        resend.Click += async (_,_)=>await Submit(true);
        custom.Click += (_,_)=> {
            address.Visibility = address.Visibility==Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if(address.Visibility==Visibility.Visible) address.Focus(FocusState.Programmatic);
            else address.Text=CloudSyncConfig.DefaultServerUrl;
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
