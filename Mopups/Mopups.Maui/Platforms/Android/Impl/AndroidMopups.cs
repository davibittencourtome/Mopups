using Android.Views;
using Android.Widget;
using AndroidX.Activity;
using AndroidX.Fragment.App;
using AsyncAwaitBestPractices;
using Mopups.Extensions;
using Microsoft.Maui.Platform;
using Mopups.Interfaces;
using Mopups.Pages;
using Mopups.Services;

namespace Mopups.Droid.Implementation;

public class AndroidMopups : IPopupPlatform
{
    private static IList<FrameLayout?> DecoreViews => GetAllFragmentDecorViews();
    private static FrameLayout? DecoreView => GetTopFragmentDecorView();

    public static bool SendBackPressed(Action? backPressedHandler = null)
    {
        var popupNavigationInstance = MopupService.Instance;

        if(popupNavigationInstance.PopupStack.Count > 0)
        {
            var lastPage = popupNavigationInstance.PopupStack[popupNavigationInstance.PopupStack.Count - 1];

            var isPreventClose = lastPage.SendBackButtonPressed();

            if(!isPreventClose)
            {
                popupNavigationInstance.PopAsync().SafeFireAndForget();
            }

            return true;
        }

        backPressedHandler?.Invoke();

        return false;
    }

    public Task AddAsync(PopupPage page)
    {
        HandleAccessibility(true, page.DisableAndroidAccessibilityHandling, page);

        var mainPage = (Element)MauiApplication.Current.Application.Windows[0].Content;
        mainPage.AddLogicalChild(page);

        var handler = page.Handler ??= new PopupPageHandler(page.Parent.FindMauiContext());

        var androidNativeView = handler.PlatformView as Android.Views.View;
        DecoreView?.AddView(androidNativeView);

        return PostAsync(androidNativeView);
    }
    
    public Task RemoveAsync(PopupPage page)
    {
        var renderer = IPopupPlatform.GetOrCreateHandler<PopupPageHandler>(page);

        if (renderer != null)
        {
            HandleAccessibility(false, page.DisableAndroidAccessibilityHandling, page);

            var nativeView = renderer.PlatformView as Android.Views.View;

            foreach (var decoreView in DecoreViews)
            {
                decoreView?.RemoveView(nativeView);
            }

            // The popup may sit in a window the lookup above didn't return (it was added while another activity was
            // current). Left there, the view outlives DisconnectHandler as an empty full-screen layer that takes every
            // touch, so it is always taken off its actual parent.
            (nativeView?.Parent as ViewGroup)?.RemoveView(nativeView);

            renderer.DisconnectHandler(); //?? no clue if works
            page.Parent?.RemoveLogicalChild(page);

            return PostAsync(DecoreView);
        }

        return Task.CompletedTask;
    }

    //! important keeps reference to pages that accessibility has applied to. This is so accessibility can be removed properly when popup is removed. #https://github.com/LuckyDucko/Mopups/issues/93
    // Keyed by popup instance, not by type: two popups of the same type can be up at once (issue #179), and each one
    // restores the views it hid.
    readonly Dictionary<PopupPage, List<Android.Views.View>> accessibilityStates = new();
    void HandleAccessibility(bool showPopup, bool disableAccessibilityHandling, PopupPage popup)
    {
        if(disableAccessibilityHandling)
        {
            return;
        }

        if(showPopup)
        {
            Page? mainPage = popup.Parent as Page ?? Application.Current?.MainPage;

            if(mainPage is null)
            {
                return;
            }

            List<Android.Views.View> views = [];

            var mainPageAndroidView = mainPage.Handler?.PlatformView as Android.Views.View;
            if(mainPageAndroidView is not null && mainPageAndroidView.ImportantForAccessibility != ImportantForAccessibility.NoHideDescendants)
            {
                views.Add(mainPageAndroidView);
            }

            int navCount = mainPage.Navigation.NavigationStack.Count;
            if(navCount > 0)
            {
                var androidView = mainPage.Navigation.NavigationStack[navCount - 1]?.Handler?.PlatformView as Android.Views.View;

                if(androidView is not null && androidView.ImportantForAccessibility != ImportantForAccessibility.NoHideDescendants)
                {
                    views.Add(androidView);
                }
            }

            int modalCount = mainPage.Navigation.ModalStack.Count;
            if(modalCount > 0)
            {
                var androidView = mainPage.Navigation.ModalStack[modalCount - 1]?.Handler?.PlatformView as Android.Views.View;
                if(androidView is not null && androidView.ImportantForAccessibility != ImportantForAccessibility.NoHideDescendants)
                {
                    views.Add(androidView);
                }
            }

            var popupCount = MopupService.Instance.PopupStack.Count;
            if(popupCount > 1)
            {
                var androidView = MopupService.Instance.PopupStack[popupCount - 2]?.Handler?.PlatformView as Android.Views.View;
                if(androidView is not null && androidView.ImportantForAccessibility != ImportantForAccessibility.NoHideDescendants)
                {
                    views.Add(androidView);
                }
            }
            
            // The same instance pushed again before it was removed must not replace the views its first push hid:
            // they would never be restored (no focus and no screen reader on the page below).
            accessibilityStates.TryAdd(popup, views);
        }

        if(accessibilityStates.TryGetValue(popup, out var hiddenViews))
        {
            foreach(var view in hiddenViews)
            {
                ProcessView(showPopup, view);
            }

            if(!showPopup)
            {
                accessibilityStates.Remove(popup);
            }
        }

        static void ProcessView(bool showPopup, Android.Views.View? view)
        {
            if(view is null)
            {
                return;
            }

            // Screen reader
            view.ImportantForAccessibility = showPopup ? ImportantForAccessibility.NoHideDescendants : ImportantForAccessibility.Auto;

            // Keyboard navigation
            ((ViewGroup)view).DescendantFocusability = showPopup ? DescendantFocusability.BlockDescendants : DescendantFocusability.AfterDescendants;
            view.ClearFocus();
        }
    }

    static Task<bool> PostAsync(Android.Views.View? nativeView)
    {
        if(nativeView == null)
        {
            return Task.FromResult(true);
        }

        // A view outside any window never runs its Post, and a push or removal awaiting it would wait forever (with
        // a removal shared by every later caller). Nothing is left to wait for in that case.
        if(!nativeView.IsAttachedToWindow)
        {
            return Task.FromResult(true);
        }

        var tcs = new TaskCompletionSource<bool>();

        nativeView.Post(() => tcs.SetResult(true));

        return tcs.Task;
    }
    
    // The activity that hosts the popups. Platform.CurrentActivity is the app activity MAUI's tracker saw last, and right
    // after a system picker (FilePicker, MediaPicker, camera) it is still MAUI's IntermediateActivity, which isn't a
    // ComponentActivity: popups were then neither added to the screen (issues #124 and #162) nor taken off it. In that
    // case the app window's activity is used.
    static ComponentActivity? HostActivity()
    {
        if (Platform.CurrentActivity is ComponentActivity currentActivity)
        {
            return currentActivity;
        }

        var windows = IPlatformApplication.Current?.Application?.Windows;
        return windows is { Count: > 0 } ? windows[0].Handler?.PlatformView as ComponentActivity : null;
    }

    static FrameLayout? GetTopFragmentDecorView()
    {
        if (HostActivity() is not ComponentActivity componentActivity)
        {
            return null;
        }

        var fragments = componentActivity.GetFragmentManager()?.Fragments;
        
        if (fragments is null || !fragments.Any())
        {
            return componentActivity.Window?.DecorView as FrameLayout;
        }

        var topFragment = fragments[^1];

        if (topFragment is DialogFragment dialogFragment)
        {
            return dialogFragment.Dialog?.Window?.DecorView as FrameLayout;
        }

        return topFragment.Activity?.Window?.DecorView as FrameLayout;
    }

    static IList<FrameLayout?> GetAllFragmentDecorViews()
    {
        IList<FrameLayout?> decoreViews = new List<FrameLayout?>();
        if (HostActivity() is not ComponentActivity componentActivity)
        {
            return decoreViews;
        }

        var fragments = componentActivity.GetFragmentManager()?.Fragments;

        if (fragments is null || !fragments.Any())
        {
            decoreViews.Add(componentActivity.Window?.DecorView as FrameLayout);
            return decoreViews;
        }

        foreach (var fragment in fragments)
        {
            if (fragment is DialogFragment dialogFragment)
            {
                decoreViews.Add(dialogFragment.Dialog?.Window?.DecorView as FrameLayout);
                continue;
            }

            decoreViews.Add(fragment.Activity?.Window?.DecorView as FrameLayout);
        }

        return decoreViews;
    }
}
