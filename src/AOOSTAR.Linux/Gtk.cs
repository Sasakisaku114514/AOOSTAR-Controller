using System.Runtime.InteropServices;

namespace AOOSTAR.Linux;

// Loaded only for --desktop. Command-line and library consumers do not require GTK.
internal static class Gtk
{
    private const string GtkLib = "libgtk-3.so.0";
    private const string GdkLib = "libgdk-3.so.0";
    private const string GObjectLib = "libgobject-2.0.so.0";
    private const string Glib = "libglib-2.0.so.0";

    internal delegate void Signal(nint widget, nint data);
    internal delegate int Timer(nint data);

    [DllImport(GtkLib)] internal static extern int gtk_init_check(nint argc, nint argv);
    [DllImport(GtkLib)] internal static extern void gtk_main();
    [DllImport(GtkLib)] internal static extern void gtk_main_quit();
    [DllImport(GtkLib)] internal static extern nint gtk_window_new(int type);
    [DllImport(GtkLib)] internal static extern void gtk_window_set_title(nint window, string title);
    [DllImport(GtkLib)] internal static extern void gtk_window_set_default_size(nint window, int width, int height);
    [DllImport(GtkLib)] internal static extern int gtk_window_set_icon_from_file(nint window, string path, nint error);
    [DllImport(GtkLib)] internal static extern nint gtk_image_new();
    [DllImport(GtkLib)] internal static extern void gtk_image_set_from_pixbuf(nint image, nint pixbuf);
    [DllImport("libgdk_pixbuf-2.0.so.0")] internal static extern nint gdk_pixbuf_new_from_file_at_scale(string path, int width, int height, int preserve, nint error);
    [DllImport(GtkLib)] internal static extern nint gtk_drawing_area_new();
    [DllImport(GtkLib)] internal static extern nint gtk_overlay_new();
    [DllImport(GtkLib)] internal static extern void gtk_overlay_add_overlay(nint overlay, nint child);
    [DllImport(GtkLib)] internal static extern nint gtk_stack_new();
    [DllImport(GtkLib)] internal static extern void gtk_stack_set_homogeneous(nint stack, int homogeneous);
    [DllImport(GtkLib)] internal static extern void gtk_stack_add_named(nint stack, nint child, string name);
    [DllImport(GtkLib)] internal static extern void gtk_stack_set_visible_child_name(nint stack, string name);
    [DllImport(GtkLib)] internal static extern void gtk_widget_set_size_request(nint widget, int width, int height);
    [DllImport(GtkLib)] internal static extern int gtk_widget_get_allocated_width(nint widget);
    [DllImport(GtkLib)] internal static extern int gtk_widget_get_allocated_height(nint widget);
    [DllImport(GtkLib)] internal static extern void gtk_widget_queue_draw(nint widget);
    [DllImport(GtkLib)] internal static extern nint gtk_button_new();
    [DllImport(GtkLib)] internal static extern nint gtk_accel_group_new();
    [DllImport(GtkLib)] internal static extern void gtk_window_add_accel_group(nint window, nint group);
    [DllImport(GtkLib)] internal static extern void gtk_widget_add_accelerator(nint widget, string signal, nint group, uint key, uint mods, int flags);
    internal delegate int DrawHandler(nint widget, nint context, nint data);
    [DllImport(GObjectLib, EntryPoint = "g_signal_connect_data")] internal static extern nuint ConnectDraw(nint instance, string signal, DrawHandler callback, nint data, nint destroy, int flags);
    [DllImport(GtkLib)] internal static extern nint gtk_scrolled_window_new(nint horizontal, nint vertical);
    [DllImport(GtkLib)] internal static extern void gtk_scrolled_window_set_policy(nint widget, int horizontal, int vertical);
    [DllImport(GtkLib)] internal static extern nint gtk_box_new(int orientation, int spacing);
    [DllImport(GtkLib)] internal static extern void gtk_box_set_homogeneous(nint box, int homogeneous);
    [DllImport(GtkLib)] internal static extern void gtk_box_pack_start(nint box, nint child, int expand, int fill, uint padding);
    [DllImport(GtkLib)] internal static extern void gtk_container_add(nint parent, nint child);
    [DllImport(GtkLib)] internal static extern void gtk_container_set_border_width(nint widget, uint width);
    [DllImport(GtkLib)] internal static extern void gtk_widget_set_name(nint widget, string name);
    [DllImport(GtkLib)] internal static extern void gtk_widget_show_all(nint widget);
    [DllImport(GtkLib)] internal static extern nint gtk_widget_get_parent(nint widget);
    [DllImport(GtkLib)] internal static extern void gtk_widget_destroy(nint widget);
    [DllImport(GtkLib)] internal static extern void gtk_widget_set_sensitive(nint widget, int sensitive);
    [DllImport(GtkLib)] internal static extern void gtk_widget_set_valign(nint widget, int align);
    [DllImport(GtkLib)] internal static extern void gtk_widget_set_tooltip_text(nint widget, string text);
    [DllImport(GtkLib)] internal static extern nint gtk_label_new(string text);
    [DllImport(GtkLib)] internal static extern void gtk_label_set_xalign(nint label, float align);
    [DllImport(GtkLib)] internal static extern void gtk_label_set_text(nint label, string text);
    [DllImport(GtkLib)] internal static extern void gtk_label_set_line_wrap(nint label, int wrap);
    [DllImport(GtkLib)] internal static extern void gtk_label_set_lines(nint label, int lines);
    [DllImport(GtkLib)] internal static extern void gtk_label_set_ellipsize(nint label, int mode);
    [DllImport(GtkLib)] internal static extern nint gtk_button_new_with_label(string text);
    [DllImport(GtkLib)] internal static extern void gtk_button_set_label(nint button, string text);
    [DllImport(GtkLib)] internal static extern nint gtk_progress_bar_new();
    [DllImport(GtkLib)] internal static extern void gtk_progress_bar_set_fraction(nint widget, double value);
    [DllImport(GtkLib)] internal static extern nint gtk_css_provider_new();
    [DllImport(GtkLib)] internal static extern int gtk_css_provider_load_from_data(nint provider, string data, nint length, nint error);
    [DllImport(GtkLib)] internal static extern void gtk_style_context_add_provider_for_screen(nint screen, nint provider, uint priority);
    [DllImport(GtkLib)] internal static extern nint gtk_clipboard_get(nint selection);
    [DllImport(GtkLib)] internal static extern void gtk_clipboard_set_text(nint clipboard, string text, int length);

    [DllImport(GdkLib)] internal static extern nint gdk_screen_get_default();
    [DllImport(GdkLib)] internal static extern nint gdk_atom_intern(string name, int onlyIfExists);

    [DllImport(GObjectLib)] internal static extern nuint g_signal_connect_data(nint instance, string signal, Signal callback, nint data, nint destroy, int flags);
    [DllImport(GObjectLib)] internal static extern void g_object_unref(nint obj);

    [DllImport(Glib)] internal static extern uint g_timeout_add(uint milliseconds, Timer callback, nint data);
    [DllImport(Glib)] internal static extern int g_source_remove(uint source);
}
