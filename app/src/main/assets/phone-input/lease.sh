# SPDX-License-Identifier: MIT
# Software-only Android targets. The reader owns the lease. EOF or a dead link
# restores it without requiring a second ADB connection. Never enable a service.
key=accessibility_soft_keyboard_mode
old=$(settings get secure "$key") || exit 1
case "$old" in 0|null) ;; *) exit 1 ;; esac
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
printf R
while read -r -t 12 response && [ "$response" = keep ]; do printf R; done
restore
trap - EXIT
[ "$(settings get secure "$key")" = "$old" ] && printf D
