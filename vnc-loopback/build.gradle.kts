// SPDX-License-Identifier: MIT
// Host-side only. Android's Java boot classpath deliberately omits ImageIO and keytool support.
plugins { `java-library` }

java {
    sourceCompatibility = JavaVersion.VERSION_17
    targetCompatibility = JavaVersion.VERSION_17
}

tasks.withType<JavaCompile>().configureEach {
    options.release.set(17)
    options.encoding = "UTF-8"
}

dependencies {
    // Also used by the existing SSH and SFTP JVM tests in :app.
    api("org.apache.sshd:sshd-sftp:2.20.1")
}
