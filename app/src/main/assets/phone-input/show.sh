# SPDX-License-Identifier: MIT
# Request a fresh keyboard layout for the already focused editor. No replayed
# touches, text injection, Back or changes to the selected input method.
key=show_ime_with_hard_keyboard
old=$(settings get secure "$key") || exit 1
case "$old" in
    1) printf OK; exit 0 ;;
    0|null) ;;
    *) exit 1 ;;
esac
restore() {
    if [ "$(settings get secure "$key")" = 1 ]; then
        if [ "$old" = null ]; then settings delete secure "$key" >/dev/null
        else settings put secure "$key" "$old"; fi
    fi
}
trap restore EXIT
trap 'exit 1' HUP INT TERM PIPE
settings put secure "$key" 1 || exit 1
[ "$(settings get secure "$key")" = 1 ] || exit 1
sleep 0.3
restore
trap - EXIT
[ "$(settings get secure "$key")" = "$old" ] && printf OK
