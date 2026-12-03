# R8 rules for the release build (isMinifyEnabled = true).
#
# No blanket -keep for us.thisness.beampixel: activities, services, receivers, the tile and
# the widget providers are kept through the merged manifest, and the app uses no reflection,
# serialization or JNI that would need more. Add a narrow -keep here if that changes.

# Keep file names and line numbers so release stack traces stay readable
# (retrace them with app/build/outputs/mapping/release/mapping.txt).
-keepattributes SourceFile,LineNumberTable
-renamesourcefileattribute SourceFile
