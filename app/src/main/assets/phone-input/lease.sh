# SPDX-License-Identifier: MIT
# One ADB shell owns the setting and restores it on stop, EOF, HUP or expiry.
# Only acknowledge a live alphabetic device in InputReader, never a request,
# a historical log entry or an unrelated physical keyboard.
key=show_ime_with_hard_keyboard
name="RdpSync UHID Keyboard"
changed=0
child=
restore() {
    if [ -n "$child" ]; then
        exec 4>&-
        # A device denied by InputReader can leave uinput waiting for an
        # open callback even after EOF. Reap only the process we started.
        kill "$child" 2>/dev/null
        sleep .1
        kill -9 "$child" 2>/dev/null
        wait "$child" 2>/dev/null
        child=
    fi
    if [ "$changed" = 1 ] && [ "$(settings get secure "$key")" = 0 ]; then
        if [ "$old" = null ]; then settings delete secure "$key" >/dev/null
        else settings put secure "$key" "$old"; fi
    fi
}
trap restore EXIT
trap 'exit 1' HUP INT TERM PIPE
present() {
    dumpsys input 2>/dev/null | sed -n "/Device [0-9][0-9]*: $name\$/,/Device [-0-9][0-9]*: /p" |
        grep -E 'KeyboardType: (2|ALPHABETIC)' >/dev/null
}
wait_device() {
    i=0
    until present; do
        i=$((i+1))
        [ "$i" -lt "$1" ] || return 1
        [ -z "$child" ] || kill -0 "$child" 2>/dev/null || return 1
        sleep .10
    done
}
# Apply before registration so the first hardware keyboard configuration
# already carries the takeover preference.
old=$(settings get secure "$key") || exit 1
case "$old" in
    0) ;;
    1|null)
        changed=1
        settings put secure "$key" 0 || exit 1
        [ "$(settings get secure "$key")" = 0 ] || exit 1 ;;
    *) exit 1 ;;
esac
if [ "$rdpsync_hardware" != 1 ] || ! wait_device 12; then
    [ -c /dev/uinput ] && [ -w /dev/uinput ] && command -v uinput >/dev/null || exit 1
    name="RdpSync-Keyboard-$$"
    # Android's mksh coprocess supplies a private, anonymous pipe and the PID.
    # No filesystem node or writer survives disconnection.
    uinput - >/dev/null 2>&1 |&
    child=$!
    exec 4>&p
    printf '{"id":1,"command":"register","name":"%s","vid":6353,"pid":20199,"bus":"usb","configuration":[{"type":100,"data":[1]},{"type":101,"data":[2,3,4,5,6,7,8,9,10,11,14,15,16,17,18,19,20,21,22,23,24,25,28,30,31,32,33,34,35,36,37,38,42,44,45,46,47,48,49,50,57]}]}\n' "$name" >&4
    wait_device 14 || exit 1
fi
# An input device can be visible in InputReader before configuration and
# settings have reached the focused app and IME. Do not signal readiness
# while the IME still sees the previous configuration.
i=0
until am get-config 2>/dev/null | grep -F qwerty >/dev/null; do
    i=$((i+1))
    [ "$i" -lt 5 ] || break
    sleep .12
done
sleep .20
# A software fallback must not route key reports to an absent UHID endpoint.
if [ -n "$child" ]; then printf R; else printf H; fi
while read -r -t 12 response; do
    case "$response" in
        keep) [ -z "$child" ] || kill -0 "$child" 2>/dev/null || break ;;
        verify) wait_device 12 || break ;;
        *) break ;;
    esac
    printf R
done
restore
trap - EXIT
[ "$(settings get secure "$key")" = "$old" ] && printf D
