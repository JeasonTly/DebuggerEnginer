package com.testengineer.agent.modules.camera

import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.params.OutputConfiguration
import android.hardware.camera2.params.SessionConfiguration
import android.os.Build
import android.os.Handler
import android.view.Surface
import java.util.concurrent.Executor

object CameraUtil {
    fun facingName(cm: CameraManager, id: String): String = when (cm.getCameraCharacteristics(id).get(CameraCharacteristics.LENS_FACING)) {
        CameraCharacteristics.LENS_FACING_BACK -> "back"
        CameraCharacteristics.LENS_FACING_FRONT -> "front"
        CameraCharacteristics.LENS_FACING_EXTERNAL -> "external"
        else -> "unknown"
    }

    /** 默认摄像头：第一个后置，没有就第一个。 */
    fun defaultId(cm: CameraManager): String? = cm.cameraIdList.firstOrNull { facingName(cm, it) == "back" } ?: cm.cameraIdList.firstOrNull()

    fun createSession(device: CameraDevice, surfaces: List<Surface>, handler: Handler, cb: CameraCaptureSession.StateCallback) {
        if (Build.VERSION.SDK_INT >= 28) {
            val exec = Executor { handler.post(it) }
            device.createCaptureSession(SessionConfiguration(SessionConfiguration.SESSION_REGULAR, surfaces.map { OutputConfiguration(it) }, exec, cb))
        } else {
            @Suppress("DEPRECATION")
            device.createCaptureSession(surfaces, cb, handler)
        }
    }

    /** 枚举摄像头：逻辑摄像头和它的物理子摄像头（API 28+）。 */
    fun inventory(cm: CameraManager): org.json.JSONArray {
        val arr = org.json.JSONArray()
        for (id in cm.cameraIdList) {
            val c = cm.getCameraCharacteristics(id)
            val caps = c.get(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES)?.toList() ?: emptyList()
            val o = org.json.JSONObject()
                .put("id", id)
                .put("facing", facingName(cm, id))
                .put("hardwareLevel", c.get(CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL) ?: -1)
                .put("focalLengths", org.json.JSONArray(c.get(CameraCharacteristics.LENS_INFO_AVAILABLE_FOCAL_LENGTHS)?.map { it.toDouble() } ?: emptyList<Double>()))
                .put("manualSensor", caps.contains(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES_MANUAL_SENSOR))
                .put("manualPostProcessing", caps.contains(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES_MANUAL_POST_PROCESSING))
                .put("logicalMultiCamera", Build.VERSION.SDK_INT >= 28 && caps.contains(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES_LOGICAL_MULTI_CAMERA))
            if (Build.VERSION.SDK_INT >= 28) o.put("physicalIds", org.json.JSONArray(c.physicalCameraIds.toList()))
            arr.put(o)
        }
        return arr
    }
}
