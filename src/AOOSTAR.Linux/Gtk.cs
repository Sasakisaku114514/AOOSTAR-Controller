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
    [DllImport(GtkLib)] internal static extern nint gtk_scale_new_with_range(int orientation, double min, double max, double step);
    [DllImport(GtkLib)] internal static extern void gtk_scale_set_draw_value(nint scale, int draw);
    [DllImport(GtkLib)] internal static extern void gtk_range_set_value(nint range, double value);
    [DllImport(GtkLib)] internal static extern nint gtk_range_get_adjustment(nint range);
    [DllImport(GtkLib)] internal static extern nint gtk_spin_button_new(nint adjustment, double climbRate, uint digits);
    [DllImport(GtkLib)] internal static extern void gtk_spin_button_set_numeric(nint spin, int numeric);
    [DllImport(GtkLib)] internal static extern void gtk_spin_button_set_update_policy(nint spin, int policy);
    [DllImport(GtkLib)] internal static extern int gtk_spin_button_get_value_as_int(nint spin);
    [DllImport(GtkLib)] internal static extern void gtk_spin_button_update(nint spin);
    [DllImport(GtkLib)] internal static extern nint gtk_toggle_button_new();
    [DllImport(GtkLib)] internal static extern void gtk_toggle_button_set_active(nint button, int active);
    [DllImport(GtkLib)] internal static extern int gtk_toggle_button_get_active(nint button);

    [DllImport(GtkLib)] internal static extern int gtk_init_check(nint argc, nint argv);
    [DllImport(GtkLib)] internal static extern void gtk_main();
    [DllImport(GtkLib)] internal static extern void gtk_main_quit();
    [DllImport(GtkLib)] internal static extern nint gtk_window_new(int type);
    [DllImport(GtkLib)] internal static extern void gtk_window_set_title(nint window, string title);
    [DllImport(GtkLib)] internal static extern void gtk_window_set_decorated(nint window, int value);
    [DllImport(GtkLib)] internal static extern void gtk_window_set_skip_taskbar_hint(nint window, int value);
    [DllImport(GtkLib)] internal static extern void gtk_window_set_keep_above(nint window, int value);
    [DllImport(GtkLib)] internal static extern void gtk_window_set_accept_focus(nint window, int value);
    [DllImport(GtkLib)] internal static extern void gtk_window_set_resizable(nint window, int value);
    [DllImport(GtkLib)] internal static extern void gtk_window_iconify(nint window);
    [DllImport(GtkLib)] internal static extern void gtk_window_fullscreen_on_monitor(nint window, nint screen, int monitor);
    [DllImport(GtkLib)] internal static extern void gtk_window_unfullscreen(nint window);
    [DllImport(GdkLib)] internal static extern int gdk_event_get_keyval(nint evt, out uint key);
    [DllImport(GdkLib)] internal static extern int gdk_screen_get_n_monitors(nint screen);
    [DllImport(GdkLib)] internal static extern nint gdk_display_get_default();
    [DllImport(GdkLib)] internal static extern nint gdk_display_get_monitor(nint display, int monitor);
    [DllImport(GdkLib)] internal static extern nint gdk_monitor_get_model(nint monitor);
    [DllImport(GdkLib)] internal static extern int gdk_monitor_get_refresh_rate(nint monitor);
    [StructLayout(LayoutKind.Sequential)]
    internal struct Rectangle { public int X, Y, Width, Height; }
    [DllImport(GdkLib)] internal static extern void gdk_screen_get_monitor_geometry(nint screen, int monitor, out Rectangle bounds);
    [DllImport(GdkLib)] internal static extern int gdk_screen_get_monitor_scale_factor(nint screen, int monitor);
    [DllImport(GtkLib)] internal static extern void gtk_window_begin_move_drag(nint window, int button, int rootX, int rootY, uint timestamp);
    [DllImport(GtkLib)] internal static extern void gtk_widget_set_halign(nint widget, int align);
    [DllImport(GtkLib)] internal static extern void gtk_widget_set_visual(nint widget, nint visual);
    [DllImport(GdkLib)] internal static extern int gdk_screen_is_composited(nint screen);
    [DllImport(GdkLib)] internal static extern nint gdk_screen_get_rgba_visual(nint screen);
    [DllImport(GdkLib)] internal static extern int gdk_event_get_button(nint evt, out uint button);
    [DllImport(GdkLib)] internal static extern int gdk_event_get_coords(nint evt, out double x, out double y);
    [DllImport(GdkLib)] internal static extern int gdk_event_get_state(nint evt, out uint state);
    [DllImport(GtkLib)] internal static extern void gtk_widget_add_events(nint widget, int events);
    [DllImport(GdkLib)] internal static extern int gdk_event_get_root_coords(nint evt, out double x, out double y);
    [DllImport(GdkLib)] internal static extern uint gdk_event_get_time(nint evt);
    [DllImport(GtkLib)] internal static extern void gtk_window_set_transient_for(nint window, nint parent);
    [DllImport(GtkLib)] internal static extern void gtk_widget_set_visible(nint widget, int visible);
    [DllImport(GtkLib)] internal static extern nint gtk_search_entry_new();
    [DllImport(GtkLib)] internal static extern nint gtk_entry_new();
    [DllImport(GtkLib)] internal static extern void gtk_entry_set_text(nint entry, string value);
    [DllImport(GtkLib)] internal static extern void gtk_widget_set_can_focus(nint widget, int focusable);
    [DllImport(GtkLib)] internal static extern nint gtk_entry_get_text(nint entry);
    [DllImport(GtkLib)] internal static extern void gtk_entry_set_placeholder_text(nint entry, string text);
    [DllImport(GtkLib)] internal static extern nint gtk_dialog_new();
    [DllImport(GtkLib)] internal static extern int gtk_show_uri_on_window(nint parent, string uri, uint timestamp, nint error);
    [DllImport(GtkLib)] internal static extern void gtk_widget_grab_focus(nint widget);
    [DllImport(GtkLib)] internal static extern nint gtk_dialog_get_content_area(nint dialog);
    [DllImport(GtkLib)] internal static extern nint gtk_dialog_add_button(nint dialog, string text, int response);
    [DllImport(GtkLib)] internal static extern int gtk_dialog_run(nint dialog);
    internal delegate int EventHandler(nint widget, nint evt, nint data);
    [DllImport(GObjectLib, EntryPoint = "g_signal_connect_data")] internal static extern nuint ConnectEvent(nint instance, string signal, EventHandler callback, nint data, nint destroy, int flags);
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
