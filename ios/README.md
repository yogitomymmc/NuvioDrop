# NuvioDrop for iOS

Для сборки нужен Mac с Xcode и SDK iPhoneOS. Минимальная версия приложения — iOS 16. Для сканирования запасного QR нужен iPhone с поддержкой VisionKit.

## Запуск из Xcode

Откройте **NuvioDrop.xcodeproj**, выберите цель NuvioDrop и в Signing & Capabilities укажите свою команду и уникальный Bundle Identifier. Выберите подключённый iPhone, затем Product → Run.

## Сборка без подписи

Из корня репозитория выполните в Терминале

```bash
bash ios/Build-local.command
```

После сборки Finder покажет неподписанный IPA. Для установки на устройство нужна подпись. Журнал находится в ios/Builds. Чтобы посмотреть анимацию без отправки, откройте Settings → Preview transfer animation.

Для тестирования соединения запустите приёмник Windows. Сначала отправьте один файл через Use Wi-Fi only, затем проверьте Send when nearby. Порядок сопряжения описан в [основной инструкции](../README.md).

Для приёма откройте **Receive files**, выберите компьютер, подтвердите код при первом подключении и нажмите **Ready to receive**. После подтверждения результаты появятся в **Файлы → На iPhone → NuvioDrop → Received**.
