using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Screen_Painter
{
    [Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
    public class MainActivity : MauiAppCompatActivity
    {
        /// <summary>
        /// Routes the Storage Access Framework folder picker result to the picker that started it.
        /// The persistable URI grant can only be taken from the result intent, which arrives here.
        /// </summary>
        protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
        {
            base.OnActivityResult(requestCode, resultCode, data);
            Platforms.Android.AndroidLocalFolderPicker.HandleActivityResult(requestCode, resultCode, data);
        }
    }
}
