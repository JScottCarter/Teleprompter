"""Lays out Blender for tuning a look: big picture of the take, the strip underneath, the Look sliders on the right.
Run by "Tune Look.bat":  blender.exe --factory-startup <take>_grade.blend -P tune_ui.py
"""
import bpy


def layout():
    win = bpy.context.window_manager.windows[0]
    sc = win.scene
    # Blender 5: each workspace picks the scene its video editor shows; the default Layout workspace has none
    for ws in bpy.data.workspaces:
        if hasattr(ws, "sequencer_scene"):
            ws.sequencer_scene = sc
    sed = sc.sequence_editor
    mv = next(s for s in sed.strips_all if s.type == "MOVIE")
    for s in sed.strips_all:
        s.select = False
    mv.select = True
    sed.active_strip = mv
    sc.frame_set(min(sc.frame_end, int(30 * sc.render.fps)))
    areas = sorted(win.screen.areas, key=lambda a: a.width * a.height, reverse=True)
    for ar in areas:
        if ar.type == "VIEW_3D":                              # the big area: the picture
            ar.type = "SEQUENCE_EDITOR"; ar.spaces.active.view_type = "PREVIEW"
        elif ar.type == "DOPESHEET_EDITOR" or ar.ui_type == "TIMELINE":   # bottom strip: scrub through the take
            ar.type = "SEQUENCE_EDITOR"; ar.spaces.active.view_type = "SEQUENCER"
        elif ar.type == "PROPERTIES":
            try: ar.spaces.active.context = "STRIP_MODIFIER"
            except TypeError: pass                            # tab not offered yet: set again below
    bpy.app.timers.register(show_sliders, first_interval=0.5)
    for ar in win.screen.areas:
        if ar.type == "SEQUENCE_EDITOR" and ar.spaces.active.view_type == "PREVIEW":
            with bpy.context.temp_override(window=win, area=ar, region=next(r for r in ar.regions if r.type == "WINDOW")):
                try: bpy.ops.sequencer.view_all_preview()
                except Exception: pass
    print("TUNE layout ready: drag the Look sliders on the right, Ctrl+S to save, then close Blender")
    return None


def show_sliders():
    """The Strip Modifiers tab exists only once the editor shows a scene with an active strip, so set it a beat later."""
    for ar in bpy.context.window_manager.windows[0].screen.areas:
        if ar.type == "PROPERTIES":
            try: ar.spaces.active.context = "STRIP_MODIFIER"
            except TypeError as e: print("TUNE could not open the Strip Modifiers tab:", e)
    return None


bpy.app.timers.register(layout, first_interval=0.5)
