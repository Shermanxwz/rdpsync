# SPDX-License-Identifier: MIT
# When UHID is unavailable, Android's shell can register a temporary hardware
# keyboard. No keys are sent through uinput. Closing stdin removes the device.
command -v uinput >/dev/null || exit 1
key=show_ime_with_hard_keyboard
name="RdpSync-Keyboard-$$"
old=$(settings get secure "$key") || exit 1
case "$old" in 0|1|null) ;; *) exit 1 ;; esac
restore() {
    if [ "$old" = 1 ] && [ "$(settings get secure "$key")" = 0 ]; then
        settings put secure "$key" 1
    fi
}
trap restore EXIT
trap 'exit 1' HUP INT TERM PIPE
exec 3>&1
{
    printf '{"id":1,"command":"register","name":"%s","vid":6353,"pid":20199,"bus":"usb","configuration":[{"type":100,"data":[1]},{"type":101,"data":[2,3,4,5,6,7,8,9,10,11,14,15,16,17,18,19,20,21,22,23,24,25,28,30,31,32,33,34,35,36,37,38,42,44,45,46,47,48,49,50,57]}]}\n' "$name"
    i=0
    until dumpsys input | grep -Fq "$name"; do
        i=$((i+1))
        [ "$i" -lt 16 ] || exit 1
        sleep 0.1
    done
    if [ "$old" = 1 ]; then
        settings put secure "$key" 0 || exit 1
        [ "$(settings get secure "$key")" = 0 ] || exit 1
    fi
    printf R >&3
    while read -r -t 12 response && [ "$response" = keep ]; do printf R >&3; done
} | uinput - >/dev/null 2>&1
restore
trap - EXIT
[ "$(settings get secure "$key")" = "$old" ] && printf D
