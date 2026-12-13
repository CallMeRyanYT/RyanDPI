package com.ryandpi.android

import android.app.Application
import android.content.ComponentCallbacks2
import android.os.Build
import com.ryandpi.android.engine.LogRepository

class RyanDpiApplication : Application() {
    override fun onCreate() {
        super.onCreate()
        val procName = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) getProcessName() else packageName
        val isVpnProcess = procName.endsWith(":vpn")
        if (!isVpnProcess) {
            LogRepository.info("RyanPrivacy Android v${BuildConfig.VERSION_NAME} initialized (isolated :vpn engine).")
        }
    }

    override fun onTrimMemory(level: Int) {
        super.onTrimMemory(level)
        if (level >= ComponentCallbacks2.TRIM_MEMORY_RUNNING_LOW) {
            // Keep UI memory footprint lean so Android LMKD never kills background apps like YouTube Shorts
            System.gc()
        }
    }
}
