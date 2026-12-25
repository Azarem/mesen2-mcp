#include "Common.h"
#include "Core/Shared/Emulator.h"
#include "Core/Shared/BaseControlManager.h"
#include "Core/Shared/KeyManager.h"
#include "Core/Shared/ShortcutKeyHandler.h"
#include "Core/Shared/Interfaces/IConsole.h"
#include "Core/Shared/Movies/TasInputProvider.h"
#include "Utilities/StringUtilities.h"
#include "Core/Shared/Interfaces/IMouseManager.h"

extern unique_ptr<IKeyManager> _keyManager;
extern unique_ptr<IMouseManager> _mouseManager;
extern unique_ptr<Emulator> _emu;

extern "C" 
{
	DllExport void __stdcall SetMousePosition(double x, double y)
	{
		KeyManager::SetMousePosition(_emu.get(), x, y);
	}

	DllExport void __stdcall SetMouseMovement(int16_t x, int16_t y)
	{
		KeyManager::SetMouseMovement(x, y);
	}

	DllExport void __stdcall UpdateInputDevices()
	{ 
		if(_keyManager) {
			_keyManager->UpdateDevices();
		} 
	}

	DllExport void __stdcall GetPressedKeys(uint16_t* keyBuffer)
	{
		vector<uint16_t> pressedKeys = KeyManager::GetPressedKeys();
		for(size_t i = 0; i < pressedKeys.size() && i < 3; i++) {
			keyBuffer[i] = pressedKeys[i];
		}
	}

	DllExport void __stdcall DisableAllKeys(bool disabled)
	{
		if(_keyManager) {
			_keyManager->SetDisabled(disabled);
		}
	}

	DllExport void __stdcall SetKeyState(uint16_t scanCode, bool state)
	{
		if(_keyManager) {
			if(_keyManager->SetKeyState(scanCode, state)) {
				_emu->GetShortcutKeyHandler()->ProcessKeys();
			}
		}
	}
	
	DllExport void __stdcall ResetKeyState()
	{
		if(_keyManager) {
			_keyManager->ResetKeyState();
		}
	}

	DllExport void __stdcall GetKeyName(uint16_t keyCode, char* outKeyName, uint32_t maxLength)
	{
		StringUtilities::CopyToBuffer(KeyManager::GetKeyName(keyCode), outKeyName, maxLength);
	}

	DllExport uint16_t __stdcall GetKeyCode(char* keyName)
	{
		if(keyName) {
			return KeyManager::GetKeyCode(keyName);
		} else {
			return 0;
		}
	}

	DllExport bool __stdcall HasControlDevice(ControllerType type)
	{
		return _emu->HasControlDevice(type);
	}

	DllExport void __stdcall ResetLagCounter()
	{
		_emu->ResetLagCounter();
	}

	DllExport uint32_t __stdcall GetLagCounter()
	{
		return _emu->GetLagCounter();
	}

	DllExport uint32_t __stdcall GetPollCounter()
	{
		IConsole* console = _emu->GetConsoleUnsafe();
		return console ? console->GetControlManager()->GetPollCounter() : 0;
	}

	DllExport bool __stdcall WasLastFrameLag()
	{
		IConsole* console = _emu->GetConsoleUnsafe();
		return console ? console->GetControlManager()->WasLastFrameLag() : false;
	}

	//Lag flags per absolute poll index: 0 = unknown, 1 = input read, 2 = lag frame
	DllExport void __stdcall GetLagLog(uint32_t startPoll, uint32_t count, uint8_t* out)
	{
		IConsole* console = _emu->GetConsoleUnsafe();
		if(console) {
			console->GetControlManager()->GetLagLog(startPoll, count, out);
		} else {
			memset(out, 0, count);
		}
	}

	DllExport void __stdcall TasSetEnabled(bool enabled)
	{
		_emu->GetTasInput()->SetEnabled(enabled);
	}

	DllExport void __stdcall TasSetAutoStart(bool autoStart)
	{
		_emu->GetTasInput()->SetAutoStart(autoStart);
	}

	DllExport void __stdcall TasSetRows(uint32_t startRow, uint32_t rowCount, uint16_t* masks)
	{
		_emu->GetTasInput()->SetRows(startRow, rowCount, masks);
	}

	DllExport void __stdcall TasTruncate(uint32_t rowCount)
	{
		_emu->GetTasInput()->Truncate(rowCount);
	}

	DllExport void __stdcall TasSetPosition(int32_t frameRow)
	{
		_emu->GetTasInput()->SetPosition(frameRow);
	}

	DllExport void __stdcall TasGetState(TasProviderState* state)
	{
		_emu->GetTasInput()->GetState(state);
	}

	DllExport void __stdcall TasGetLagLog(uint32_t startRow, uint32_t count, uint8_t* out)
	{
		_emu->GetTasInput()->GetLagLog(startRow, count, out);
	}

	DllExport SystemMouseState __stdcall GetSystemMouseState(void* rendererHandle)
	{
		if(_mouseManager) {
			return _mouseManager->GetSystemMouseState(rendererHandle);
		}
		SystemMouseState state = {};
		return state;
	}

	DllExport bool __stdcall CaptureMouse(int32_t x, int32_t y, int32_t width, int32_t height, void* rendererHandle)
	{
		if(_mouseManager) {
			return _mouseManager->CaptureMouse(x, y, width, height, rendererHandle);
		}
		return false;
	}

	DllExport void __stdcall ReleaseMouse()
	{
		if(_mouseManager) {
			_mouseManager->ReleaseMouse();
		}
	}

	DllExport void __stdcall SetSystemMousePosition(int32_t x, int32_t y)
	{
		if(_mouseManager) {
			_mouseManager->SetSystemMousePosition(x, y);
		}
	}

	DllExport void __stdcall SetCursorImage(CursorImage image)
	{
		if(_mouseManager) {
			_mouseManager->SetCursorImage(image);
		}
	}

	DllExport double __stdcall GetPixelScale()
	{
		if(_mouseManager) {
			return _mouseManager->GetPixelScale();
		}
		return 1.0;
	}
}
