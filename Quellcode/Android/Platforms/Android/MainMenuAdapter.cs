using Android.Content;
using Android.Widget;
using NativeView = Android.Views.View;
using NativeViewGroup = Android.Views.ViewGroup;

namespace WebUntisAuswertung.Mobile;

internal sealed class MainMenuAdapter(Context context, string[] items)
    : ArrayAdapter<string>(context, global::Android.Resource.Layout.SelectDialogItem, items)
{
    public override NativeView GetView(int position, NativeView? convertView, NativeViewGroup parent)
    {
        var view = base.GetView(position, convertView, parent);
        if (view is TextView { Context: { } rowContext } text)
        {
            using var icon = GetItem(position) == "Offene Stunden" ? rowContext.GetDrawable(Resource.Drawable.open_periods) : null;
            text.SetCompoundDrawablesRelativeWithIntrinsicBounds(icon, null, null, null);
            text.CompoundDrawablePadding = (int)(8 * rowContext.Resources!.DisplayMetrics!.Density);
        }
        return view;
    }
}
