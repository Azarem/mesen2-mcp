#include "pch.h"
#include "Shared/Movies/TasInputProvider.h"
#include "Shared/Emulator.h"
#include "Shared/BaseControlManager.h"
#include "Shared/BaseControlDevice.h"
#include "Shared/Interfaces/IConsole.h"
#include "SNES/Input/SnesController.h"

namespace
{
	//Maps bit n of a TAS mask to the SnesController button
	constexpr SnesController::Buttons MaskButtons[12] = {
		SnesController::Buttons::A,
		SnesController::Buttons::B,
		SnesController::Buttons::X,
		SnesController::Buttons::Y,
		SnesController::Buttons::L,
		SnesController::Buttons::R,
		SnesController::Buttons::Up,
		SnesController::Buttons::Down,
		SnesController::Buttons::Left,
		SnesController::Buttons::Right,
		SnesController::Buttons::Select,
		SnesController::Buttons::Start
	};
}

TasInputProvider::TasInputProvider(Emulator* emu)
{
	_emu = emu;
}

BaseControlManager* TasInputProvider::GetControlManager()
{
	IConsole* console = _emu->GetConsoleUnsafe();
	return console ? console->GetControlManager() : nullptr;
}

void TasInputProvider::ApplyMask(BaseControlDevice* device, uint16_t mask)
{
	for(int i = 0; i < 12; i++) {
		device->SetBitValue((uint8_t)MaskButtons[i], (mask & (1 << i)) != 0);
	}
}

bool TasInputProvider::SetInput(BaseControlDevice* device)
{
	if(!_enabled || device->GetControllerType() != ControllerType::SnesController) {
		return false;
	}

	BaseControlManager* controlManager = GetControlManager();
	if(!controlManager) {
		return false;
	}

	int port = -1;
	for(uint32_t i = 0; i < PortCount; i++) {
		if(controlManager->GetControlDeviceByIndex((uint8_t)i).get() == device) {
			port = (int)i;
			break;
		}
	}
	if(port < 0) {
		return false;
	}

	auto lock = _lock.AcquireSafe();

	int64_t row = (int64_t)controlManager->GetPollCounter() - _pollBase;
	uint16_t mask = 0;
	if(row >= 0 && (uint64_t)(row + 1) * PortCount <= _rows.size()) {
		mask = _rows[(size_t)row * PortCount + port];
	} else if(row >= 0) {
		_endReached = true;
	}

	ApplyMask(device, mask);
	return true;
}

void TasInputProvider::ProcessNotification(ConsoleNotificationType type, void* parameter)
{
	switch(type) {
		case ConsoleNotificationType::BeforeGameUnload:
		case ConsoleNotificationType::EmulationStopped:
			//The control manager of the unloaded console is gone together with its provider list
			_registered = false;
			break;

		case ConsoleNotificationType::GameLoaded:
			_registered = false;
			_emu->UnregisterInputProvider(this);
			if(_enabled) {
				_emu->RegisterInputProvider(this);
				_registered = true;
				if(_autoStart) {
					SetPosition(0);
				}
			}
			break;

		case ConsoleNotificationType::GameReset:
			if(_enabled && _autoStart) {
				SetPosition(0);
			}
			break;

		default:
			break;
	}
}

void TasInputProvider::SetEnabled(bool enabled)
{
	auto emuLock = _emu->AcquireLock(false);
	_enabled = enabled;
	if(!enabled) {
		_autoStart = false;
	}
	if(enabled && !_registered) {
		_emu->RegisterInputProvider(this);
		_registered = true;
	} else if(!enabled && _registered) {
		_emu->UnregisterInputProvider(this);
		_registered = false;
	}
	_endReached = false;
}

void TasInputProvider::SetAutoStart(bool autoStart)
{
	auto lock = _lock.AcquireSafe();
	_autoStart = autoStart;
}

bool TasInputProvider::IsEnabled()
{
	return _enabled;
}

void TasInputProvider::SetRows(uint32_t startRow, uint32_t rowCount, const uint16_t* masks)
{
	auto lock = _lock.AcquireSafe();
	size_t needed = ((size_t)startRow + rowCount) * PortCount;
	if(_rows.size() < needed) {
		_rows.resize(needed, 0);
	}
	if(rowCount > 0 && masks) {
		memcpy(_rows.data() + (size_t)startRow * PortCount, masks, (size_t)rowCount * PortCount * sizeof(uint16_t));
	}
	_endReached = false;
}

void TasInputProvider::Truncate(uint32_t rowCount)
{
	auto lock = _lock.AcquireSafe();
	_rows.resize((size_t)rowCount * PortCount);
	_endReached = false;
}

void TasInputProvider::SetPosition(int32_t frameRow)
{
	BaseControlManager* controlManager = GetControlManager();
	if(!controlManager) {
		return;
	}
	auto lock = _lock.AcquireSafe();
	_pollBase = (int64_t)controlManager->GetPollCounter() - (int64_t)frameRow;
	_endReached = false;
}

void TasInputProvider::GetState(TasProviderState* state)
{
	auto lock = _lock.AcquireSafe();
	BaseControlManager* controlManager = GetControlManager();
	uint32_t counter = controlManager ? controlManager->GetPollCounter() : 0;

	state->PollBase = _pollBase;
	state->BufferRows = (uint32_t)(_rows.size() / PortCount);
	state->PollCounter = counter;
	state->Frame = (int32_t)((int64_t)counter - _pollBase);
	state->Enabled = _enabled;
	state->EndReached = _endReached;
	state->InputReadSoFar = controlManager ? controlManager->WasInputReadSoFar() : false;
}

uint16_t TasInputProvider::GetMask(uint32_t row, uint32_t port)
{
	auto lock = _lock.AcquireSafe();
	if(port >= PortCount || ((size_t)row + 1) * PortCount > _rows.size()) {
		return 0;
	}
	return _rows[(size_t)row * PortCount + port];
}

void TasInputProvider::GetLagLog(uint32_t startRow, uint32_t count, uint8_t* out)
{
	BaseControlManager* controlManager = GetControlManager();
	auto lock = _lock.AcquireSafe();
	int64_t first = (int64_t)startRow + _pollBase;
	for(uint32_t i = 0; i < count; i++) {
		int64_t poll = first + i;
		if(!controlManager || poll < 0) {
			out[i] = 0;
		} else {
			controlManager->GetLagLog((uint32_t)poll, 1, &out[i]);
		}
	}
}
