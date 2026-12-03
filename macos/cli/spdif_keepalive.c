// spdif_keepalive.c — Ultra-lightweight CoreAudio S/PDIF optical carrier keep-alive.
// Targets ONLY the specified CoreAudio Device UID (never touches speakers/headphones).
// Build: clang -O2 -Wall -framework AudioToolbox -framework CoreFoundation spdif_keepalive.c -o ~/.local/bin/sonos-spdif-keepalive
// Exits with status 3 when the device goes away (unplug, or a sleep that drops it) instead of
// running on with a queue that plays nowhere; `sonos-beam keepalive on` (or Beam.app) starts it again.

#include <AudioToolbox/AudioToolbox.h>
#include <CoreFoundation/CoreFoundation.h>
#include <signal.h>
#include <stdio.h>
#include <string.h>

static volatile sig_atomic_t g_stop = 0;
static volatile sig_atomic_t g_device_gone = 0;

static void handle_sig(int sig) {
    (void)sig;
    g_stop = 1;
    CFRunLoopStop(CFRunLoopGetMain());
}

static void aq_callback(void *userData, AudioQueueRef aq, AudioQueueBufferRef buf) {
    (void)userData;
    if (g_stop) return;
    memset(buf->mAudioData, 0, buf->mAudioDataBytesCapacity);
    buf->mAudioDataByteSize = buf->mAudioDataBytesCapacity;
    AudioQueueEnqueueBuffer(aq, buf, 0, NULL);
}

// kAudioDevicePropertyDeviceIsAlive changed: stop when the device is no longer alive.
static OSStatus device_alive_listener(AudioObjectID dev, UInt32 count, const AudioObjectPropertyAddress *addrs, void *userData) {
    (void)count;
    (void)addrs;
    (void)userData;
    UInt32 alive = 1;
    UInt32 size = sizeof(alive);
    AudioObjectPropertyAddress a = { kAudioDevicePropertyDeviceIsAlive, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain };
    if (AudioObjectGetPropertyData(dev, &a, 0, NULL, &size, &alive) != noErr || alive == 0) {
        g_device_gone = 1;
        g_stop = 1;
        CFRunLoopStop(CFRunLoopGetMain());
    }
    return noErr;
}

// The AudioObjectID of the device with this UID, or kAudioObjectUnknown.
static AudioObjectID device_for_uid(CFStringRef uid) {
    AudioObjectID dev = kAudioObjectUnknown;
    UInt32 size = sizeof(dev);
    AudioObjectPropertyAddress a = { kAudioHardwarePropertyTranslateUIDToDevice, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain };
    if (AudioObjectGetPropertyData(kAudioObjectSystemObject, &a, sizeof(uid), &uid, &size, &dev) != noErr) return kAudioObjectUnknown;
    return dev;
}

int main(int argc, char **argv) {
    if (argc < 2) {
        fprintf(stderr, "Usage: %s <CoreAudioDeviceUID>\n", argv[0]);
        return 2;
    }

    signal(SIGTERM, handle_sig);
    signal(SIGINT, handle_sig);

    AudioStreamBasicDescription fmt;
    memset(&fmt, 0, sizeof(fmt));
    fmt.mSampleRate       = 48000.0;
    fmt.mFormatID         = kAudioFormatLinearPCM;
    fmt.mFormatFlags      = kAudioFormatFlagIsSignedInteger | kAudioFormatFlagIsPacked;
    fmt.mFramesPerPacket  = 1;
    fmt.mChannelsPerFrame = 2;
    fmt.mBitsPerChannel   = 16;
    fmt.mBytesPerFrame    = 4;
    fmt.mBytesPerPacket   = 4;

    AudioQueueRef aq = NULL;
    OSStatus err = AudioQueueNewOutput(&fmt, aq_callback, NULL, CFRunLoopGetMain(), kCFRunLoopCommonModes, 0, &aq);
    if (err != noErr || !aq) {
        fprintf(stderr, "AudioQueueNewOutput failed: %d\n", (int)err);
        return 1;
    }

    CFStringRef uid = CFStringCreateWithCString(kCFAllocatorDefault, argv[1], kCFStringEncodingUTF8);
    AudioObjectID dev = device_for_uid(uid);
    err = AudioQueueSetProperty(aq, kAudioQueueProperty_CurrentDevice, &uid, sizeof(uid));
    CFRelease(uid);
    if (err != noErr || dev == kAudioObjectUnknown) {
        fprintf(stderr, "Device %s not found (AudioQueueSetProperty(CurrentDevice): %d)\n", argv[1], (int)err);
        AudioQueueDispose(aq, true);
        return 1;
    }
    AudioObjectPropertyAddress aliveAddr = { kAudioDevicePropertyDeviceIsAlive, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain };
    if (AudioObjectAddPropertyListener(dev, &aliveAddr, device_alive_listener, NULL) != noErr) {
        fprintf(stderr, "warning: cannot watch device %s for removal\n", argv[1]);
    }

    // 3 silent buffers of 1 second each -> wakes only ~1x/sec (<0.01% CPU)
    const UInt32 bufBytes = 48000 * 4;
    for (int i = 0; i < 3; i++) {
        AudioQueueBufferRef buf = NULL;
        if (AudioQueueAllocateBuffer(aq, bufBytes, &buf) != noErr) {
            AudioObjectRemovePropertyListener(dev, &aliveAddr, device_alive_listener, NULL);
            AudioQueueDispose(aq, true);
            return 1;
        }
        memset(buf->mAudioData, 0, bufBytes);
        buf->mAudioDataByteSize = bufBytes;
        AudioQueueEnqueueBuffer(aq, buf, 0, NULL);
    }

    err = AudioQueueStart(aq, NULL);
    if (err != noErr) {
        fprintf(stderr, "AudioQueueStart failed: %d\n", (int)err);
        AudioObjectRemovePropertyListener(dev, &aliveAddr, device_alive_listener, NULL);
        AudioQueueDispose(aq, true);
        return 1;
    }

    // CFRunLoopRun returns when stopped (signal, device gone); loop in case it returns otherwise.
    while (!g_stop) {
        CFRunLoopRun();
    }

    AudioObjectRemovePropertyListener(dev, &aliveAddr, device_alive_listener, NULL);
    AudioQueueStop(aq, true);
    AudioQueueDispose(aq, true);
    if (g_device_gone) {
        fprintf(stderr, "Device %s went away; exiting\n", argv[1]);
        return 3;
    }
    return 0;
}
